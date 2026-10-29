package com.modi.connect.transports.usb

import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import java.net.*
import java.util.concurrent.atomic.AtomicBoolean

/** ADB device tcp services terminate on loopback. Accepting bytes is not MoDi authentication. */
class UsbLoopbackListener(localPort: Int, private val maximumConnections: Int = 128) : ITransport, ITransportListener {
    init { require(localPort in 0..65535 && maximumConnections in 1..128) }
    override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.usb"), TransportDeliveryMode.ByteStream, 65536)
    private val gate = Any()
    private val root = SupervisorJob()
    private val server = ServerSocket(localPort, maximumConnections, InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)))
    val port: Int = server.localPort
    private val owned = mutableSetOf<UsbStreamConnection>()
    private val accepted = Channel<UsbStreamConnection>(maximumConnections)
    private val reading = AtomicBoolean(false)
    private var closing: Deferred<Unit>? = null
    private val accepting = CoroutineScope(root + Dispatchers.IO).launch(start = CoroutineStart.LAZY) { acceptCore() }
    init { accepting.start() }
    override fun accept(): Flow<ITransportConnection> = flow {
        check(reading.compareAndSet(false, true)) { "One host owns USB listener admission" }
        try {
            for (child in accepted) {
                if (child.state != TransportConnectionState.Connected) { child.close(); continue }
                // first()/take() abort collection after successfully receiving this child.
                // Collection completion must not close it; the listener retains resource ownership.
                emit(child)
            }
        } finally { reading.set(false) }
    }
    private suspend fun acceptCore() {
        try {
            while (root.isActive) {
                val socket = server.accept()
                val child = synchronized(gate) {
                    if (closing != null || owned.size >= maximumConnections) { socket.close(); null }
                    else {
                        try { UsbStreamConnection(socket, descriptor) { released -> synchronized(gate) { owned.remove(released) }; Unit }.also { owned.add(it) } }
                        catch (error: Exception) { socket.close(); throw error }
                    }
                }
                if (child != null) accepted.send(child)
            }
        } catch (error: Exception) {
            if (synchronized(gate) { closing == null }) { accepted.close(error); requestClose() }
        } finally { accepted.close() }
    }
    private fun requestClose(): Deferred<Unit> = synchronized(gate) {
        closing ?: run {
            val children = owned.toList(); val cleanup = SupervisorJob()
            CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                try {
                    server.close(); root.cancel(); root.join()
                    val failures = supervisorScope { children.map { async { runCatching { it.close() }.exceptionOrNull() } }.awaitAll().filterNotNull() }
                    if (failures.isNotEmpty()) throw IllegalStateException("USB child cleanup did not converge", failures.first()).also { failure -> failures.drop(1).forEach(failure::addSuppressed) }
                } finally { cleanup.complete() }
            }.also { closing = it; it.start() }
        }
    }
    suspend fun close() { requestClose().await() }
}
