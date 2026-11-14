package com.modi.connect.state

import kotlinx.coroutines.*
import com.modi.connect.core.plugins.*

/** One retained native episode over a pre-authorized durable cycle. The callback must validate
 * real Session authentication, not transport reachability. No endpoint or UI authority is persisted. */
class DurableRecoveryOperation(private val state: NextCoreStateStore, private val scopeId: String,
    private val authorized: () -> Boolean, private val cleanup: suspend () -> Unit,
    private val restore: suspend () -> Boolean, private val notify: () -> Unit, private val retryDelayMillis: Long = 1000) {
    private val gate = Any(); private val lifetime = SupervisorJob()
    private var running: Deferred<Boolean>? = null; private var stopping: Deferred<Unit>? = null
    private var stopped = false
    @Volatile var successfulAttempt: RecoveryAttempt? = null
        private set
    @Volatile var notificationFailed = false
        private set
    @Volatile var lastAttemptFailure: String? = null
        private set
    private val cycle = state.getSnapshot().recoveries.single { it.scope == scopeId }.cycle
    private var terminalFailure: Throwable? = null
    val isRunning get() = synchronized(gate) { running?.isCompleted == false }
    init { require(retryDelayMillis in 0..60000); require(state.getSnapshot().recoveries.count { it.scope == scopeId } == 1) }
    suspend fun run(): Boolean {
        val task = synchronized(gate) {
            if (stopped && running == null) return false
            running ?: CoroutineScope(lifetime + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                try { runCore() }
                catch (error: Throwable) { if (error !is CancellationException) terminalFailure = error; throw error }
            }.also { running = it }
        }
        task.start()
        return try { task.await() } catch (cancelled: CancellationException) { if (lifetime.isCancelled) false else throw cancelled }
    }
    private suspend fun runCore(): Boolean {
        try {
            while (true) {
                currentCoroutineContext().ensureActive()
                if (!authorized()) { state.stopRecovery(scopeId, cycle); return false }
                try { cleanup() }
                catch (cancelled: CancellationException) { throw cancelled }
                catch (error: Throwable) { state.blockRecoveryForCleanup(scopeId, cycle); throw error }
                val attempt = synchronized(gate) {
                    if (stopped || lifetime.isCancelled) return false
                    if (!authorized()) { state.stopRecovery(scopeId, cycle); return false }
                    state.tryReserveAttempt(scopeId, cycle)
                } ?: return false
                val succeeded = try { restore() }
                catch (cancelled: CancellationException) { throw cancelled }
                catch (error: Exception) {
                    lastAttemptFailure = error.javaClass.simpleName
                    if (error is ServiceAccessException && error.code == PluginFailureCode.CleanupIncomplete) { state.blockRecoveryForCleanup(scopeId, cycle); throw error }
                    false
                }
                synchronized(gate) {
                    if (stopped || lifetime.isCancelled) return false
                    if (!authorized()) { state.stopRecovery(scopeId, cycle); return false }
                    state.completeAttempt(attempt, succeeded)
                    if (succeeded) { successfulAttempt = attempt; return true }
                }
                if (state.tryClaimExhaustedNotification(scopeId, cycle)) {
                    try { notify() } catch (error: Exception) { notificationFailed = true; lastAttemptFailure = error.javaClass.simpleName }
                    return false
                }
                delay(retryDelayMillis)
            }
        } catch (cancelled: CancellationException) { if (lifetime.isCancelled) return false else throw cancelled }
    }
    fun continueAfterSuccess(): DurableRecoveryOperation = synchronized(gate) {
        check(!stopped && running?.isCompleted == true && successfulAttempt != null && authorized()) { "A live successful episode is required" }
        state.renewAuthenticatedCycle(checkNotNull(successfulAttempt))
        val next = DurableRecoveryOperation(state, scopeId, authorized, cleanup, restore, notify, retryDelayMillis)
        stopped = true
        stopping = CompletableDeferred(Unit); lifetime.cancel(); next
    }
    /** Persists Stop before cancellation. The retained cleanup does not belong to the caller's coroutine. */
    fun requestStop(): Deferred<Unit> {
        val task = synchronized(gate) {
            stopping ?: run {
                var persistence: Throwable? = null
                try { state.stopRecovery(scopeId, cycle) } catch (error: Throwable) { persistence = error }
                finally { stopped = true; lifetime.cancel() }
                val cleanupRoot = SupervisorJob()
                CoroutineScope(cleanupRoot + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        val failures = mutableListOf<Throwable>(); persistence?.let(failures::add)
                        synchronized(gate) { running }?.join()
                        terminalFailure?.let(failures::add)
                        try { cleanup() }
                        catch (error: Throwable) { failures.add(error); try { state.blockRecoveryForCleanup(scopeId, cycle) } catch (write: Throwable) { failures.add(write) } }
                        lifetime.join()
                        if (failures.isNotEmpty()) throw IllegalStateException("Recovery cleanup did not converge", failures.first()).apply { failures.drop(1).forEach(::addSuppressed) }
                    } finally { cleanupRoot.complete() }
                }.also { stopping = it }
            }
        }
        task.start(); return task
    }
    suspend fun stop() { requestStop().await() }
}
