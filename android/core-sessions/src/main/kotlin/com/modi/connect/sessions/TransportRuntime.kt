package com.modi.connect.sessions

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import java.util.Collections
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** Protected native role registry, not a business service. Attachment never discovers/connects/pairs. */
class TransportRuntime(private val isCurrentPlugin: (PluginInstanceId) -> Boolean) : IPlugin {
    private val gate = Any()
    private val providers = linkedMapOf<TransportProviderId, Entry>()
    private val connections = mutableMapOf<ConnectionId, ITransportConnection>()
    private var initialized = false; private var closing = false; private var stop: Deferred<Unit>? = null
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.transports"), "modi.core", "0.1.0", "^0.1.12", roles = listOf(PluginRole.CoreService))
    }
    override suspend fun initialize(context: IPluginContext) { currentCoroutineContext().ensureActive(); context.resources.defer { release() }; synchronized(gate) { initialized = true } }
    suspend fun attach(manifest: PluginManifest, plugin: IPlugin, context: IPluginContext) {
        if (PluginRole.Transport !in manifest.roles) return
        currentCoroutineContext().ensureActive(); require(manifest.id == context.pluginId && plugin is ITransport)
        val descriptor = plugin.descriptor
        val entry = synchronized(gate) {
            check(!closing && providers.size < 128 && descriptor.id !in providers) { "Duplicate provider or unavailable role registry" }
            Entry(descriptor, plugin, context.instanceId, context.resources.createChild()).also { providers[descriptor.id] = it }
        }
        try { context.resources.defer { remove(entry) } }
        catch (error: Exception) { withContext(NonCancellable) { remove(entry) }; throw error }
    }
    private fun live(entry: Entry) = initialized && !closing && !entry.closing && entry.failure == null && isCurrentPlugin(entry.owner)
    fun getProviders(): List<TransportProviderDescriptor> = synchronized(gate) {
        Collections.unmodifiableList(providers.values.filter(::live).map { it.descriptor }.sortedBy { it.id.value })
    }
    fun getDiscoveryProviders(): List<TransportProviderDescriptor> = synchronized(gate) {
        java.util.Collections.unmodifiableList(providers.values.filter { live(it) && it.plugin is ITransportDiscovery }.map { it.descriptor })
    }
    fun getPreparationProviders(): List<TransportProviderDescriptor> = synchronized(gate) {
        java.util.Collections.unmodifiableList(providers.values.filter { live(it) && it.plugin is ITransportPreparation }.map { it.descriptor })
    }
    /** Native explicit local preparation only. Passive discovery never calls it. */
    suspend fun prepareLocalEndpoints(provider: TransportProviderId): List<com.modi.connect.core.connectivity.TransportEndpoint> {
        val entry = require(provider); val preparation = entry.plugin as? ITransportPreparation ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val call = entry.scope.resources.createChild(); var result: List<com.modi.connect.core.connectivity.TransportEndpoint>? = null
        try {
            val work = call.resources.launch { require(entry); result = preparation.prepareLocalEndpoints(); currentCoroutineContext().ensureActive() }
            work.awaitCompletion(); currentCoroutineContext().ensureActive(); require(entry)
            val captured = checkNotNull(result).take(9); require(captured.size in 1..8 && captured.distinct().size == captured.size && captured.all { it.value.isNotBlank() })
            return java.util.Collections.unmodifiableList(captured)
        } finally { withContext(NonCancellable) { call.release() } }
    }
    private fun require(provider: TransportProviderId): Entry = synchronized(gate) {
        providers[provider]?.takeIf(::live) ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
    }
    private fun require(entry: Entry) = synchronized(gate) {
        if (providers[entry.descriptor.id] !== entry || !live(entry)) throw ServiceAccessException(PluginFailureCode.Unavailable)
    }
    suspend fun discover(provider: TransportProviderId): List<TransportObservation> {
        val entry = require(provider); val discovery = entry.plugin as? ITransportDiscovery ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val call = entry.scope.resources.createChild(); var result: List<TransportObservation>? = null
        try {
            val work = call.resources.launch { require(entry); result = discovery.discover(); currentCoroutineContext().ensureActive() }
            work.awaitCompletion(); currentCoroutineContext().ensureActive(); require(entry)
            val captured = checkNotNull(result).take(1025); require(captured.size <= 1024) { "Observation budget exceeded" }; return Collections.unmodifiableList(captured)
        } finally { withContext(NonCancellable) { call.release() } }
    }
    suspend fun connect(provider: TransportProviderId, request: TransportConnectRequest): ITransportConnection {
        require(request.generation.value > 0 && (request.expectedPeer == null || request.expectedPeer!!.value.isNotBlank()) && (request.intent != ConnectionIntent.TrustedReconnect || request.expectedPeer != null) && request.endpoint.value.isNotBlank())
        val entry = require(provider); val connector = entry.plugin as? ITransportConnector ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val call = entry.scope.resources.createChild(); var result: ITransportConnection? = null
        try {
            val work = call.resources.launch {
                require(entry); val wire = connector.connect(request)
                synchronized(gate) {
                    check(wire.id.value != UUID(0, 0) && wire.descriptor.id == provider && wire.state == TransportConnectionState.Connected &&
                        connections.size < 256 && wire.id !in connections) { "Invalid or duplicate physical ownership" }
                    connections[wire.id] = wire
                }
                try { call.resources.defer { closeOwned(wire) } }
                catch (registration: Exception) {
                    withContext(NonCancellable) {
                        try { closeOwned(wire) } catch (cleanup: Exception) {
                            synchronized(gate) { entry.failure = "late-connect-cleanup:${cleanup.javaClass.simpleName}" }; registration.addSuppressed(cleanup)
                        }
                    }
                    throw registration
                }
                result = wire; currentCoroutineContext().ensureActive(); require(entry)
            }
            work.awaitCompletion(); currentCoroutineContext().ensureActive(); require(entry)
            return OwnedConnection(entry, checkNotNull(result), call)
        } catch (opening: Exception) {
            withContext(NonCancellable) { try { call.release() } catch (cleanup: Exception) { opening.addSuppressed(cleanup) } }
            throw opening
        }
    }
    /** Native-authorized listener only; accepted reachability is never authentication. */
    fun accept(provider: TransportProviderId): Flow<ITransportConnection> = flow {
        val entry = require(provider); val listener = entry.plugin as? ITransportListener ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val listening = entry.scope.resources.createChild()
        val queue = kotlinx.coroutines.channels.Channel<ITransportConnection>(1)
        val work = listening.resources.launch {
            var failure: Throwable? = null
            try {
                listener.accept().collect { wire ->
                    val accepted = adoptAccepted(entry, wire)
                    try { currentCoroutineContext().ensureActive(); require(entry); queue.send(accepted) }
                    catch (error: Throwable) { withContext(NonCancellable) { accepted.close() }; throw error }
                }
            } catch (error: Throwable) { failure = error; throw error }
            finally { queue.close(failure) }
        }
        try { for (accepted in queue) { try { currentCoroutineContext().ensureActive(); require(entry) } catch (error: Throwable) { withContext(NonCancellable) { accepted.close() }; throw error }; emit(accepted) } }
        finally {
            work.requestCancel()
            withContext(NonCancellable) {
                try { listening.release() }
                finally { while (true) { val unclaimed = queue.tryReceive().getOrNull() ?: break; unclaimed.close() } }
            }
        }
    }
    private suspend fun adoptAccepted(entry: Entry, wire: ITransportConnection): ITransportConnection {
        synchronized(gate) {
            check(wire.id.value != UUID(0, 0) && wire.descriptor.id == entry.descriptor.id && wire.state == TransportConnectionState.Connected &&
                connections.size < 256 && wire.id !in connections) { "Invalid or duplicate accepted ownership" }
            connections[wire.id] = wire
        }
        var resources: IChildResourceScope? = null
        try {
            val owned = entry.scope.resources.createChild(); resources = owned; owned.resources.defer { closeOwned(wire) }
            return OwnedConnection(entry, wire, owned)
        } catch (registration: Throwable) {
            withContext(NonCancellable) {
                try { closeOwned(wire) } catch (cleanup: Throwable) {
                    synchronized(gate) { entry.failure = "late-accept-cleanup:${cleanup.javaClass.simpleName}" }; registration.addSuppressed(cleanup)
                } finally { resources?.release() }
            }
            throw registration
        }
    }
    private suspend fun closeOwned(wire: ITransportConnection) {
        wire.close(); synchronized(gate) { if (connections[wire.id] === wire) connections.remove(wire.id) }
    }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { body() } finally { root.complete() } }
    }
    private suspend fun remove(entry: Entry) {
        val task = synchronized(gate) {
            entry.closing = true
            entry.stop ?: operation {
                try { entry.scope.release(); check(entry.failure == null) { "Native role cleanup remains incomplete" } }
                catch (error: Exception) { synchronized(gate) { entry.failure = error.javaClass.simpleName }; throw error }
                synchronized(gate) { if (providers[entry.descriptor.id] === entry) providers.remove(entry.descriptor.id) }; Unit
            }.also { entry.stop = it; it.start() }
        }
        task.start(); task.await()
    }
    override suspend fun release() {
        val task = synchronized(gate) {
            closing = true
            stop ?: operation {
                val all = synchronized(gate) { providers.values.toList() }; val errors = mutableListOf<Throwable>()
                for (entry in all) try { remove(entry) } catch (error: Exception) { errors.add(error) }
                if (errors.isNotEmpty()) throw CoreSessionCleanupException(errors)
            }.also { stop = it; it.start() }
        }
        task.start(); task.await()
    }
    private class Entry(val descriptor: TransportProviderDescriptor, val plugin: IPlugin, val owner: PluginInstanceId, val scope: IChildResourceScope) {
        var closing = false; var failure: String? = null; var stop: Deferred<Unit>? = null
    }
    private inner class OwnedConnection(private val entry: Entry, private val wire: ITransportConnection, private val resources: IChildResourceScope) : ITransportConnection {
        private val ending = AtomicBoolean()
        override val id get() = wire.id
        override val descriptor get() = wire.descriptor
        override val state get() = wire.state
        private fun check() { if (ending.get()) throw ServiceAccessException(PluginFailureCode.Unavailable); require(entry) }
        override suspend fun send(payload: ByteArray): TransportSendReceipt { check(); return wire.send(payload) }
        override fun receive(): Flow<ByteArray> = flow { check(); wire.receive().collect { check(); emit(it) } }
        override suspend fun close() { ending.set(true); resources.release() }
    }
}
