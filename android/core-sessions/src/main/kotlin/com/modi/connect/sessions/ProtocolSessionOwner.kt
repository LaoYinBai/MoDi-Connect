package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect

/** Native consumer of one two-party protocol session, never discovery/connect/pair or wire decoding.
 * Caller obtains the physical owner through confirmed-target/listener policy. Own topology, not another Session's. */
class ProtocolSessionOwner private constructor(private val session: SessionRegistry.SessionHandle,
    private val protocol: IProtocolControl, private val revokeCompanions: suspend (ProtocolSessionBinding) -> Unit) {
    private val gate = Any()
    private val lifetime = Job()
    private var bytes: IProtocolConnectionUsage? = null
    private var lease: IProtocolSessionLease? = null
    private var opening: Deferred<Unit>? = null
    private var monitor: Deferred<Unit>? = null
    private var closing: Deferred<Unit>? = null
    private var closed = false
    private var failure: PluginFailure? = null
    companion object {
        suspend fun open(sessions: SessionRegistry, connection: ConnectionLeasePool.ConnectionOwner, remote: PeerId,
            sessionOwner: PluginInstanceId, protocolOwner: PluginInstanceId, protocol: IProtocolControl, resources: IResourceScope,
            revokeCompanions: suspend (ProtocolSessionBinding) -> Unit): ProtocolSessionOwner {
            currentCoroutineContext().ensureActive()
            val owner = ProtocolSessionOwner(sessions.open(remote, sessionOwner), protocol, revokeCompanions)
            val task = synchronized(owner.gate) {
                owner.operation { owner.openCore(connection, protocolOwner, resources) }.also { owner.opening = it }
            }
            try {
                task.start(); task.await()
                synchronized(owner.gate) { check(owner.closing == null) { "Session revoked during initialization" } }
                return owner
            } catch (opening: Exception) {
                withContext(NonCancellable) { try { owner.close() } catch (cleanup: Exception) { opening.addSuppressed(cleanup) } }
                throw opening
            }
        }
    }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
            try { body() } finally { root.complete() }
        }
    }
    private suspend fun <T> owned(body: suspend () -> T): T = coroutineScope {
        val handle = lifetime.invokeOnCompletion { cancel(CancellationException("Protocol session closing")) }
        try { ensureActive(); body() } finally { handle.dispose() }
    }
    private suspend fun openCore(connection: ConnectionLeasePool.ConnectionOwner, protocolOwner: PluginInstanceId, resources: IResourceScope) = owned {
        val use = connection.acquireProtocolUsage(resources, session, protocolOwner)
        synchronized(gate) { bytes = use }
        resources.defer { close() } // LIFO before byte release.
        currentCoroutineContext().ensureActive()
        val active = protocol.openSession(use.binding, use)
        synchronized(gate) { lease = active }
        val snapshot = active.getSnapshot()
        check(snapshot.binding == use.binding && snapshot.phase == ProtocolSessionPhase.Authenticated && protocol.isCurrentAuthenticated(use.binding)) {
            "Protocol did not authenticate the exact owned binding"
        }
        currentCoroutineContext().ensureActive()
        synchronized(gate) { monitor = operation { observe(active, use.binding) }.also { it.start() } }
    }
    fun getSnapshot(): ProtocolSessionSnapshot = synchronized(gate) {
        val use = checkNotNull(bytes) { "No protocol binding allocated" }
        if (closed) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Closed, emptyList(), failure)
        failure?.let { return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Failed, emptyList(), it) }
        if (closing != null) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Closing, emptyList())
        val snapshot = lease?.getSnapshot()
        if (snapshot == null || snapshot.binding != use.binding) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Authenticating, emptyList())
        if (snapshot.phase == ProtocolSessionPhase.Authenticated && !protocol.isCurrentAuthenticated(use.binding))
            return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Revoked, emptyList(), PluginFailure(PluginFailureCode.Unauthorized, "Protocol authority revoked"))
        ProtocolSessionSnapshot(snapshot.binding, snapshot.phase, snapshot.peerCapabilities, snapshot.failure)
    }
    private suspend fun observe(active: IProtocolSessionLease, binding: ProtocolSessionBinding) {
        try {
            owned { active.watch().collect { snapshot ->
                if (snapshot.binding != binding || snapshot.phase != ProtocolSessionPhase.Authenticated || !protocol.isCurrentAuthenticated(binding)) {
                    synchronized(gate) { failure = snapshot.failure }; beginClose(); throw CancellationException("Protocol authority changed")
                }
            } }
            if (lifetime.isActive) {
                synchronized(gate) { failure = PluginFailure(PluginFailureCode.Unavailable, "Protocol state stream ended") }; beginClose()
            }
        } catch (cancelled: CancellationException) {
            if (lifetime.isActive && synchronized(gate) { closing == null }) {
                synchronized(gate) { failure = PluginFailure(PluginFailureCode.Unavailable, "Protocol state subscription cancelled") }; beginClose()
            }
        } catch (error: Exception) {
            synchronized(gate) { failure = PluginFailure(PluginFailureCode.InternalFailure, "protocol-state:${error.javaClass.simpleName}") }; beginClose()
        }
        // Never await our own close here: its retained operation joins this observer.
    }
    private fun beginClose(): Deferred<Unit> = synchronized(gate) {
        closing ?: operation { closeCore() }.also { closing = it; it.start() }
    }
    suspend fun close() { val task = beginClose(); task.start(); task.await() }
    private suspend fun closeCore() {
        val failures = mutableListOf<Exception>()
        lifetime.cancel()
        opening?.let { try { it.await() } catch (_: Exception) { /* Startup error is separate from cleanup. */ } }
        monitor?.let { try { it.await() } catch (error: Exception) { failures.add(error) } }
        bytes?.let { try { revokeCompanions(it.binding) } catch (error: Exception) { failures.add(error) } }
        lease?.let { try { it.close() } catch (error: Exception) { failures.add(error) } }
        bytes?.let { try { it.release() } catch (error: Exception) { failures.add(error) } }
        if (failures.isNotEmpty()) {
            val reason = PluginFailure(PluginFailureCode.CleanupIncomplete, "Protocol session cleanup did not converge")
            synchronized(gate) { failure = reason }; session.markFailed(reason)
            throw IllegalStateException(reason.diagnostic).also { result -> failures.forEach(result::addSuppressed) }
        }
        try { session.requestClose(); session.completeClose() }
        catch (error: Exception) {
            val reason = PluginFailure(PluginFailureCode.CleanupIncomplete, "Session topology cleanup did not converge")
            synchronized(gate) { failure = reason }; session.markFailed(reason); throw IllegalStateException(reason.diagnostic, error)
        }
        synchronized(gate) { closed = true }
    }
}
