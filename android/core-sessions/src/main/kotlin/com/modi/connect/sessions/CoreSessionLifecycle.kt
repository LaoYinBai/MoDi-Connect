package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import java.util.Collections
import java.util.UUID

internal class CoreSessionCleanupException(failures: List<Throwable>) : IllegalStateException("Core session cleanup incomplete", failures.firstOrNull()) {
    init { failures.drop(1).forEach(::addSuppressed) }
}
/** Protected Session plugin's lifecycle ownership, not a duplicate authenticated state or a discovery/Connect API. */
internal class CoreSessionLifecycle(private val sessions: SessionRegistry, private val protocol: IProtocolControl,
    private val protocolOwner: () -> PluginInstanceId, private val revoke: suspend (ProtocolSessionBinding) -> Unit,
    private val context: IPluginContext, private val sessionAuthenticated: (suspend (ProtocolSessionOwner, IResourceScope) -> Unit)?) {
    private val gate = Any()
    private val entries = linkedMapOf<UUID, Entry>()
    private var closing = false
    private var stop: Deferred<Unit>? = null
    private val reaper: IOwnedWork
    init {
        check(context.resources is IChildResourceScopeFactory) { "Child scope support required" }
        reaper = context.resources.launch {
            while (currentCoroutineContext().isActive) {
                delay(1000)
                try { reap() } catch (_: CoreSessionCleanupException) { /* Retained entry/snapshot records failure; no global failure. */ }
            }
        }
    }
    suspend fun open(connection: ConnectionLeasePool.ConnectionOwner, peer: PeerId,
        bind: (suspend (ProtocolSessionBinding, IProtocolConnectionUsage) -> IProtocolSessionLease)? = null): ProtocolSessionOwner {
        currentCoroutineContext().ensureActive()
        val entry = synchronized(gate) {
            if (closing || entries.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
            Entry(context.resources.createChild()).also { entries[it.id] = it }
        }
        try {
            val owner = ProtocolSessionOwner.open(sessions, connection, peer, context.instanceId, protocolOwner(), protocol, entry.scope.resources, revoke, bind)
            synchronized(gate) { entry.session = owner }; sessionAuthenticated?.invoke(owner, entry.scope.resources); entry.opened.complete(Unit)
            currentCoroutineContext().ensureActive()
            synchronized(gate) { if (!closing) return owner }
            throw CancellationException("Session host stopped during authentication")
        } catch (opening: Exception) {
            entry.opened.complete(Unit)
            withContext(NonCancellable) { try { closeEntry(entry).await() } catch (cleanup: Exception) { opening.addSuppressed(cleanup) } }
            throw opening
        }
    }
    fun findAuthenticated(id: com.modi.connect.core.connectivity.SessionId): ProtocolSessionOwner = synchronized(gate) {
        val entry = entries.values.singleOrNull { it.failure == null && it.opened.isCompleted && !it.opened.isCancelled && it.session?.getSnapshot()?.binding?.sessionId == id }
        val owner = entry?.session
        if (closing || owner?.getSnapshot()?.phase != ProtocolSessionPhase.Authenticated) throw ServiceAccessException(PluginFailureCode.Unavailable)
        owner
    }
    suspend fun closeIdle(id: com.modi.connect.core.connectivity.SessionId): Boolean {
        currentCoroutineContext().ensureActive()
        val owner = synchronized(gate) {
            if (closing) throw ServiceAccessException(PluginFailureCode.Unavailable)
            entries.values.singleOrNull { it.session?.getSnapshot()?.binding?.sessionId == id }?.session
        }
        return owner?.tryCloseIdle() ?: true
    }
    suspend fun closeSession(id: com.modi.connect.core.connectivity.SessionId): Boolean {
        currentCoroutineContext().ensureActive()
        val entry = synchronized(gate) {
            if (closing) throw ServiceAccessException(PluginFailureCode.Unavailable)
            entries.values.singleOrNull { it.session?.getSnapshot()?.binding?.sessionId == id }
        } ?: return false
        closeEntry(entry).await()
        return true
    }
    fun getSessionOwners(): List<ProtocolSessionOwner> = synchronized(gate) {
        Collections.unmodifiableList(
            entries.values.filter { it.session != null && it.failure == null && it.opened.isCompleted && !it.opened.isCancelled }
                .map { it.session!! }
        )
    }
    fun getSnapshots(): List<ProtocolSessionSnapshot> {
        val snapshot = synchronized(gate) { entries.values.filter { it.session != null } }
        return Collections.unmodifiableList(snapshot.map { entry ->
            val state = entry.session!!.getSnapshot()
            entry.failure?.let { ProtocolSessionSnapshot(state.binding, ProtocolSessionPhase.Failed, state.peerCapabilities, it, emptyList()) } ?: state
        })
    }
    suspend fun reap() {
        val snapshot = synchronized(gate) { entries.values.filter { it.session != null && it.failure == null } }
        val failures = mutableListOf<Throwable>()
        for (entry in snapshot) {
            currentCoroutineContext().ensureActive()
            if (entry.session!!.getSnapshot().phase !in setOf(ProtocolSessionPhase.Closed, ProtocolSessionPhase.Failed, ProtocolSessionPhase.Revoked, ProtocolSessionPhase.Closing)) continue
            try { closeEntry(entry).await() }
            catch (cancelled: CancellationException) { currentCoroutineContext().ensureActive(); failures.add(cancelled) }
            catch (error: Exception) { failures.add(error) }
        }
        if (failures.isNotEmpty()) throw CoreSessionCleanupException(failures)
    }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { body() } finally { root.complete() } }
    }
    private fun closeEntry(entry: Entry): Deferred<Unit> = synchronized(gate) {
        entry.close ?: operation {
            var failure: Exception? = null
            try { entry.scope.release() } catch (error: Exception) { failure = error }
            entry.opened.await() // Cancel scope FIRST, then join pending authentication admission.
            val error = failure
            if (error != null) {
                synchronized(gate) { entry.failure = PluginFailure(PluginFailureCode.CleanupIncomplete, "core-session:${error.javaClass.simpleName}") }
                throw error
            }
            synchronized(gate) { if (entries[entry.id] === entry) entries.remove(entry.id) }; Unit
        }.also { entry.close = it; it.start() }
    }
    suspend fun stop() {
        val task = synchronized(gate) {
            closing = true
            stop ?: operation { stopCore() }.also { stop = it; it.start() }
        }
        task.start(); task.await()
    }
    private suspend fun stopCore() {
        val failures = mutableListOf<Throwable>()
        reaper.requestCancel()
        try { reaper.awaitCompletion() } catch (_: CancellationException) { } catch (error: Exception) { failures.add(error) }
        val snapshot = synchronized(gate) { entries.values.toList() }
        val tasks = snapshot.map(::closeEntry)
        for (task in tasks) try { task.await() } catch (error: Exception) { failures.add(error) }
        if (failures.isNotEmpty()) throw CoreSessionCleanupException(failures)
    }
    private class Entry(val scope: IChildResourceScope) {
        val id: UUID = UUID.randomUUID()
        val opened = CompletableDeferred<Unit>()
        var session: ProtocolSessionOwner? = null
        @Volatile var failure: PluginFailure? = null
        var close: Deferred<Unit>? = null
    }
}
