package com.modi.connect.transports.p2p.android

import android.content.Context
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.p2p.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** Android GO + independent P2P UDP, not LAN. Init never creates/deletes a Group. Explicit preparation
 * owns a newly created Group; an existing Group is borrowed and never removed by this plugin. */
class AndroidP2pTransportPlugin internal constructor(private val native: IAndroidP2pGroupOperations, private val port: Int) :
    IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportPreparation {
    constructor(context: Context) : this(AndroidP2pGroupOperations(context), 12345)
    private val gate = Any(); private val commands = Mutex(); private val udp = P2pTransportPlugin(); private var listener: P2pUdpListener? = null
    private var initialized = false; private var closing = false; private var stop: Deferred<Unit>? = null
    private var ownedFingerprint: String? = null; private var unresolvedCreation = false
    override val descriptor get() = udp.descriptor
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive(); synchronized(gate) { check(!initialized && !closing) }
        context.resources.defer { release() }; udp.initialize(context); synchronized(gate) { initialized = true }
    }
    private fun requireOpen() = synchronized(gate) { check(initialized && !closing) { "P2P provider stopped" } }
    override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> = commands.withLock {
        requireOpen(); currentCoroutineContext().ensureActive()
        var group = native.observe()
        if (group == null) {
            withContext(NonCancellable) {
                unresolvedCreation = true
                try { native.create() } catch (error: Exception) { if (error !is P2pCreateOutcomeUnknownException) unresolvedCreation = false; throw error }
                group = native.observe() ?: error("Created P2P group not observable")
                check(group!!.isGroupOwner && group!!.fingerprint.isNotBlank()) { "P2P group ownership could not be established" }
                ownedFingerprint = group!!.fingerprint; unresolvedCreation = false
            }
        }
        currentCoroutineContext().ensureActive(); requireOpen()
        val ready = checkNotNull(group); check(ready.isGroupOwner && ready.ownerIpv4 != null) { "Android P2P GO IPv4 unavailable" }
        val server = listener ?: P2pUdpListener("0.0.0.0", port, descriptor.maximumSendBytes).also { listener = it }
        listOf(TransportEndpoint.parse("udp://${ready.ownerIpv4}:${server.port}"))
    }
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        requireOpen(); commands.withLock { val group = native.observe(); check(group != null) { "Prepare or establish Wi-Fi Direct Group first" } }
        return udp.connect(request)
    }
    override fun accept(): Flow<ITransportConnection> = flow {
        requireOpen(); val server = commands.withLock { checkNotNull(listener) { "Explicit P2P invitation preparation is required" } }
        emitAll(server.accept())
    }
    override suspend fun release() {
        val task = synchronized(gate) {
            closing = true
            stop ?: run {
                val root = SupervisorJob(); CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try { stopCore() } finally { root.complete() }
                }.also { stop = it }
            }
        }
        task.start(); task.await()
    }
    private suspend fun stopCore() {
        val errors = mutableListOf<Throwable>()
        try { udp.release() } catch (error: Throwable) { errors.add(error) }
        commands.withLock {
            try { listener?.close() } catch (error: Throwable) { errors.add(error) }
            try {
                val own = ownedFingerprint
                if (own != null || unresolvedCreation) {
                    if (own == null && unresolvedCreation) error("P2P creation may complete late; refusing to claim cleanup or remove an unknown Group")
                    val current = native.observe()
                    when {
                        current == null -> { ownedFingerprint = null; unresolvedCreation = false }
                        own != null && current.fingerprint == own -> { native.remove(); check(native.observe() == null) { "P2P Group removal not confirmed" }; ownedFingerprint = null; unresolvedCreation = false }
                        else -> error("P2P Group ownership changed/unknown; refusing removal")
                    }
                }
                native.close()
            } catch (error: Throwable) { errors.add(error) }
        }
        if (errors.isNotEmpty()) throw IllegalStateException("P2P cleanup incomplete", errors.first()).also { error -> errors.drop(1).forEach(error::addSuppressed) }
    }
}
