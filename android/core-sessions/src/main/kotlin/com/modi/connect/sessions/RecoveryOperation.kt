package com.modi.connect.sessions

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.util.UUID

data class RecoveryTarget(val peer: PeerId, val session: SessionId, val business: BusinessInstanceId,
    val generation: ExecutionGeneration, val provider: TransportProviderId)
enum class RecoveryPhase { Created, Preparing, Attempting, Waiting, TransportAvailable, Exhausted, CleanupBlocked, Cancelled, Faulted }
data class RecoverySnapshot(val phase: RecoveryPhase, val attempts: Int, val notificationFailed: Boolean)

/** One core-owned intent/target/generation. Transport candidate is never protocol/authenticated/business Ready. */
class RecoveryOperation(val target: RecoveryTarget, private val valid: () -> Boolean,
    private val prepareCleanup: suspend () -> Boolean,
    private val attempt: suspend (RecoveryTarget, Int) -> ITransportConnection?,
    private val notifyExhausted: (RecoveryTarget) -> Unit, private val retryDelayMillis: Long = 1000) {
    private val gate = Any()
    private val root = SupervisorJob()
    private var running: Deferred<Unit>? = null
    private var stopping: Deferred<Unit>? = null
    private var stopRequested = false
    private var notificationFailed = false
    private var attempts = 0
    private var phase = RecoveryPhase.Created
    private var candidate: ITransportConnection? = null
    val snapshot get() = synchronized(gate) { RecoverySnapshot(phase, attempts, notificationFailed) }
    init {
        require(retryDelayMillis in 0..60000 && target.peer.value.isNotBlank() && target.session.value.isNotBlank() &&
            target.business.value != UUID(0, 0) && target.generation.value > 0)
    }
    suspend fun run() {
        val operation = synchronized(gate) {
            running ?: if (stopRequested) null else CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) { runCore() }.also { running = it }
        } ?: return
        operation.start()
        try { operation.await() }
        catch (error: CancellationException) { if (!synchronized(gate) { stopRequested && phase == RecoveryPhase.Cancelled }) throw error }
    }
    private fun allowed(): Boolean {
        if (synchronized(gate) { stopRequested }) return false
        return valid()
    }
    private fun cancelState() { synchronized(gate) { phase = RecoveryPhase.Cancelled } }
    private suspend fun runCore() {
        try {
            while (true) {
                if (!allowed()) { cancelState(); return }
                synchronized(gate) { if (stopRequested) return; phase = RecoveryPhase.Preparing }
                if (!prepareCleanup()) { synchronized(gate) { if (!stopRequested) phase = RecoveryPhase.CleanupBlocked }; return }
                if (!allowed()) { cancelState(); return }
                val number = synchronized(gate) { if (stopRequested) return; phase = RecoveryPhase.Attempting; ++attempts }
                val acquired = attempt(target, number)
                if (acquired != null) {
                    synchronized(gate) { candidate = acquired }
                    if (!allowed()) { closeCandidate(); cancelState(); return }
                    if (acquired.descriptor.id != target.provider || acquired.state != TransportConnectionState.Connected) {
                        closeCandidate(); error("Recovery returned another provider or unavailable stream")
                    }
                    synchronized(gate) { if (!stopRequested) phase = RecoveryPhase.TransportAvailable }
                    return
                }
                if (!allowed()) { cancelState(); return }
                val exhausted = synchronized(gate) {
                    if (stopRequested) return
                    if (attempts == 5) { phase = RecoveryPhase.Exhausted; true } else { phase = RecoveryPhase.Waiting; false }
                }
                if (exhausted) break
                delay(retryDelayMillis)
            }
            try { notifyExhausted(target) } catch (_: Exception) { synchronized(gate) { notificationFailed = true } }
        } catch (error: CancellationException) { if (synchronized(gate) { stopRequested }) cancelState() else throw error }
        catch (error: Exception) { synchronized(gate) { if (!stopRequested && phase != RecoveryPhase.CleanupBlocked) phase = RecoveryPhase.Faulted }; throw error }
    }
    fun takeCandidate(): ITransportConnection? {
        if (!allowed()) return null
        return synchronized(gate) {
            if (stopRequested || phase != RecoveryPhase.TransportAvailable) null else candidate.also { candidate = null }
        }
    }
    private suspend fun closeCandidate(): Unit = withContext(NonCancellable) {
        val owned = synchronized(gate) { candidate } ?: return@withContext
        try {
            owned.close(); check(owned.state == TransportConnectionState.Closed)
            synchronized(gate) { if (candidate === owned) candidate = null }
        } catch (error: Exception) { synchronized(gate) { phase = RecoveryPhase.CleanupBlocked }; throw error }
    }
    suspend fun stop() {
        val operation = synchronized(gate) {
            stopping ?: run {
                stopRequested = true
                if (phase !in listOf(RecoveryPhase.Exhausted, RecoveryPhase.Faulted, RecoveryPhase.CleanupBlocked)) phase = RecoveryPhase.Cancelled
                val current = running; val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        root.cancel()
                        if (current != null) try { current.await() } catch (error: Exception) {
                            if (snapshot.phase != RecoveryPhase.Faulted && error !is CancellationException) throw error
                        }
                        root.join(); closeCandidate()
                    } finally { cleanup.complete() }
                }.also { stopping = it }
            }
        }
        operation.start(); operation.await()
    }
}
