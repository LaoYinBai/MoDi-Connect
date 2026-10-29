package com.modi.connect.transports.p2p

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.emitAll

/** Restart-only root. Initialization registers cleanup, never connects/probes.
 * In-flight creation and returned connections stay owned until actual close succeeds. */
class P2pTransportPlugin internal constructor(transport: ITransport, private val connector: ITransportConnector,
    private val maximumConnections: Int = 128) : IPlugin, ITransport, ITransportConnector, ITransportListener {
    constructor() : this(P2pUdpConnector())
    private constructor(connector: P2pUdpConnector) : this(connector, connector)
    constructor(listenAddress: String, listenPort: Int) : this(P2pUdpConnector()) { listen = listenAddress to listenPort }
    private val gate = Any()
    private val owned = mutableSetOf<OwnedConnection>()
    private val pending = mutableSetOf<CompletableDeferred<Unit>>()
    private var initialized = false
    private var stopping: Deferred<Unit>? = null
    private var listen: Pair<String, Int>? = null
    private var listener: P2pUdpListener? = null
    val listeningPort: Int? get() = synchronized(gate) { listener?.port }
    override val descriptor = transport.descriptor
    internal val ownedConnectionCount get() = synchronized(gate) { owned.size + (listener?.ownedConnectionCount ?: 0) }
    init { require(descriptor.id == TransportProviderId.parse("transport.p2p") && maximumConnections in 1..128) }
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("builtin.transport.p2p"), "modi.core", "0.1.0", "^0.1.5",
            deployment = PluginDeployment.SingleEnd, roles = listOf(PluginRole.Transport), providedCapabilities = listOf(CapabilityId.parse("transport.p2p")))
    }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        synchronized(gate) {
            check(!initialized && stopping == null) { "P2P provider cannot be reinitialized" }
            context.resources.defer { stop() }
            listen?.let { (address, port) -> listener = P2pUdpListener(address, port, descriptor.maximumSendBytes) }
            initialized = true
        }
    }
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        currentCoroutineContext().ensureActive(); val completion = CompletableDeferred<Unit>()
        synchronized(gate) {
            check(initialized && stopping == null && owned.size + pending.size < maximumConnections) { "P2P provider unavailable or budget exceeded" }
            pending.add(completion)
        }
        var acquired: OwnedConnection? = null
        try {
            val child = OwnedConnection(connector.connect(request)); acquired = child
            val closing = synchronized(gate) { owned.add(child); stopping != null }
            check(!closing && child.descriptor.id == descriptor.id && child.state == TransportConnectionState.Connected) { "Late or incompatible P2P creation result" }
            currentCoroutineContext().ensureActive(); return child
        } catch (error: Exception) {
            withContext(NonCancellable) { try { acquired?.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) } }
            throw error
        } finally { synchronized(gate) { pending.remove(completion) }; completion.complete(Unit) }
    }
    override suspend fun release() { stop() }
    override fun accept(): Flow<ITransportConnection> = flow {
        val current = synchronized(gate) {
            check(initialized && stopping == null) { "P2P provider not active" }
            listener ?: error("P2P listener not configured")
        }
        emitAll(current.accept())
    }
    private suspend fun stop() {
        val operation = synchronized(gate) {
            stopping ?: run {
                val creations = pending.toList(); val existing = owned.toList(); val listening = listener; val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        val failures = mutableListOf<Exception>()
                        supervisorScope {
                            val closes = existing.associateWith { child -> async { child.close() } }.toMutableMap()
                            val listenerClose = listening?.let { async { it.close() } }
                            creations.awaitAll(); val children = synchronized(gate) { owned.toList() }
                            children.forEach { child -> if (child !in closes) closes[child] = async { child.close() } }
                            for (close in closes.values) try { close.await() } catch (error: Exception) { failures.add(error) }
                            if (listenerClose != null) try { listenerClose.await() } catch (error: Exception) { failures.add(error) }
                        }
                        if (failures.isNotEmpty()) throw IllegalStateException("P2P provider cleanup did not converge", failures.first()).also { failure -> failures.drop(1).forEach(failure::addSuppressed) }
                    } finally { root.complete() }
                }.also { stopping = it }
            }
        }
        operation.start(); operation.await()
    }
    private inner class OwnedConnection(private val connection: ITransportConnection) : ITransportConnection {
        private val closeGate = Any(); private var closing: Deferred<Unit>? = null
        override val id = connection.id
        override val descriptor = connection.descriptor
        override val state get() = connection.state
        override suspend fun send(payload: ByteArray) = connection.send(payload)
        override fun receive(): Flow<ByteArray> = connection.receive()
        override suspend fun close() {
            val operation = synchronized(closeGate) {
                closing ?: run {
                    val root = SupervisorJob()
                    CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                        try {
                            connection.close(); check(connection.state == TransportConnectionState.Closed) { "P2P connection did not confirm Closed" }
                            synchronized(gate) { owned.remove(this@OwnedConnection) }; Unit
                        } finally { root.complete() }
                    }.also { closing = it }
                }
            }
            operation.start(); operation.await()
        }
    }
}
