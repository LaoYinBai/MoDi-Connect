package com.modi.connect.transports.lan

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException
import java.net.*
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Passive bytes, not authenticated identity. Listener alone owns the socket; a source owns its queue/sends. */
class LanUdpListener(bindAddress: String, localPort: Int, maximumSendBytes: Int = 1200,
    private val queueCapacity: Int = 64, private val maximumPeers: Int = 128) : ITransport, ITransportListener {
    init { require(localPort in 0..65535 && maximumSendBytes in 1..65507 && queueCapacity in 1..256 && maximumPeers in 1..128) }
    override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.lan"), TransportDeliveryMode.Message, maximumSendBytes)
    private val gate = Any()
    private val root = SupervisorJob()
    private val socket = DatagramSocket(InetSocketAddress(bindAddress(bindAddress), localPort))
    val port: Int = socket.localPort
    private val active = mutableMapOf<InetSocketAddress, PeerConnection>()
    private val owned = mutableSetOf<PeerConnection>()
    internal val ownedConnectionCount get() = synchronized(gate) { owned.size }
    private val accepted = Channel<PeerConnection>(maximumPeers)
    private val reader = AtomicBoolean(false)
    private val started = CompletableDeferred<Unit>()
    private var stopping: Deferred<Unit>? = null
    private val receive = CoroutineScope(root + Dispatchers.IO).launch { started.await(); receiveCore() }
    init { started.complete(Unit) }
    override fun accept(): Flow<ITransportConnection> = flow {
        check(reader.compareAndSet(false, true)) { "One host owns listener admission" }
        try { for (child in accepted) if (child.state == TransportConnectionState.Connected) emit(child) else child.close() }
        finally { reader.set(false) }
    }
    private fun receiveCore() {
        try {
            val buffer = ByteArray(65535)
            while (root.isActive) {
                val packet = DatagramPacket(buffer, buffer.size); socket.receive(packet); val endpoint = packet.socketAddress as InetSocketAddress
                var fresh = false
                val child = synchronized(gate) {
                    if (stopping != null) return
                    active[endpoint] ?: if (packet.length <= descriptor.maximumSendBytes && owned.size < maximumPeers) {
                        PeerConnection(endpoint).also { active[endpoint] = it; owned.add(it); fresh = true }
                    } else null
                }
                if (child != null) {
                    if (fresh && !accepted.trySend(child).isSuccess) child.requestClose()
                    else child.push(buffer, packet.length)
                }
            }
        } catch (error: Exception) {
            if (synchronized(gate) { stopping == null }) {
                val children = synchronized(gate) { owned.toList() }; children.forEach { it.fail(error) }; accepted.close(error)
                closeOperation().start()
            }
        } finally { accepted.close() }
    }
    private fun forgetActive(child: PeerConnection) = synchronized(gate) { if (active[child.endpoint] === child) active.remove(child.endpoint); Unit }
    private fun closeOperation(): Deferred<Unit> = synchronized(gate) {
        stopping ?: run {
            val children = owned.toList(); val cleanup = SupervisorJob()
            CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                try {
                    val operations = children.map { it.requestClose() }
                    socket.close(); root.cancel(); receive.join(); root.join()
                    val failures = mutableListOf<Exception>()
                    for (operation in operations) try { operation.await() } catch (error: Exception) { failures.add(error) }
                    if (failures.isNotEmpty()) throw IllegalStateException("LAN listener child cleanup did not converge", failures.first()).also { failure -> failures.drop(1).forEach(failure::addSuppressed) }
                } finally { cleanup.complete() }
            }.also { stopping = it }
        }
    }
    suspend fun close() { val operation = closeOperation(); operation.start(); operation.await() }
    private inner class PeerConnection(val endpoint: InetSocketAddress) : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor get() = this@LanUdpListener.descriptor
        private val phase = AtomicReference(TransportConnectionState.Connected)
        override val state get() = phase.get()
        private val received = Channel<ByteArray>(queueCapacity)
        private val reader = AtomicBoolean(false)
        private val sendGate = Mutex()
        private val closeGate = Any()
        private var closing: Deferred<Unit>? = null
        fun push(buffer: ByteArray, count: Int) {
            if (state != TransportConnectionState.Connected) return
            if (count > descriptor.maximumSendBytes) { fail(IOException("Source datagram exceeds LAN limit")); return }
            if (!received.trySend(buffer.copyOf(count)).isSuccess && state == TransportConnectionState.Connected) fail(IOException("Source receive queue capacity exceeded"))
        }
        fun fail(error: Exception) {
            if (!phase.compareAndSet(TransportConnectionState.Connected, TransportConnectionState.Failed)) return
            received.close(error); forgetActive(this)
        }
        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            require(payload.size <= descriptor.maximumSendBytes); ensureConnected()
            return withContext(Dispatchers.IO) { sendGate.withLock {
                ensureActive(); ensureConnected(); socket.send(DatagramPacket(payload, payload.size, endpoint))
                ensureActive(); ensureConnected(); TransportSendReceipt(payload.size)
            } }
        }
        override fun receive(): Flow<ByteArray> = flow {
            check(reader.compareAndSet(false, true)) { "One reader owns a source connection" }
            try { for (packet in received) emit(packet) } finally { reader.set(false) }
        }
        fun requestClose(): Deferred<Unit> = synchronized(closeGate) {
            closing ?: run {
                phase.set(TransportConnectionState.Closing); received.close(); forgetActive(this)
                val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        // A child must never close the shared socket to interrupt its own send.
                        sendGate.withLock { phase.set(TransportConnectionState.Closed); synchronized(gate) { owned.remove(this@PeerConnection) }; Unit }
                    } finally { cleanup.complete() }
                }.also { closing = it; it.start() }
            }
        }
        override suspend fun close() { requestClose().await() }
        private fun ensureConnected() { check(state == TransportConnectionState.Connected && synchronized(gate) { stopping == null }) { "LAN source connection unavailable" } }
    }
    companion object {
        private fun bindAddress(value: String): InetAddress {
            val parts = value.split('.'); require(parts.size == 4 && parts.all { it.isNotEmpty() && it.all(Char::isDigit) && it.toIntOrNull() in 0..255 })
            return InetAddress.getByAddress(parts.map { it.toInt().toByte() }.toByteArray())
        }
    }
}
