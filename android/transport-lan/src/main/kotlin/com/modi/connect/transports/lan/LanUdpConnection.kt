package com.modi.connect.transports.lan

import com.modi.connect.core.plugins.ConnectionId
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** One socket, queue and I/O lifetime per connection; no shared UDP or P2P/audio dependency. */
internal class LanUdpConnection(private val socket: DatagramSocket, override val descriptor: TransportProviderDescriptor, queueCapacity: Int) : ITransportConnection {
    override val id = ConnectionId.new()
    private val phase = AtomicReference(TransportConnectionState.Connected)
    override val state get() = phase.get()
    private val root = SupervisorJob()
    private val received = Channel<ByteArray>(queueCapacity)
    private val reader = AtomicBoolean(false)
    private val sendGate = Mutex()
    private val closeGate = Any()
    private var closing: Deferred<Unit>? = null
    private val receive = CoroutineScope(root + Dispatchers.IO).launch { receiveCore() }

    override suspend fun send(payload: ByteArray): TransportSendReceipt {
        require(payload.size <= descriptor.maximumSendBytes)
        ensureConnected()
        return withContext(Dispatchers.IO) {
            sendGate.withLock {
                ensureActive(); ensureConnected()
                socket.send(DatagramPacket(payload, payload.size))
                ensureActive(); ensureConnected(); TransportSendReceipt(payload.size)
            }
        }
    }
    override fun receive(): Flow<ByteArray> = flow {
        check(reader.compareAndSet(false, true)) { "One data-plane reader owns a physical connection" }
        try { for (packet in received) emit(packet) } finally { reader.set(false) }
    }
    private fun receiveCore() {
        try {
            val buffer = ByteArray(descriptor.maximumSendBytes + 1)
            while (root.isActive) {
                val packet = DatagramPacket(buffer, buffer.size); socket.receive(packet)
                if (packet.length > descriptor.maximumSendBytes) throw IOException("Received datagram exceeds declared LAN limit")
                if (!received.trySend(buffer.copyOf(packet.length)).isSuccess) throw IOException("LAN receive queue capacity exceeded")
            }
        } catch (error: Exception) {
            if (phase.compareAndSet(TransportConnectionState.Connected, TransportConnectionState.Failed)) received.close(error)
            socket.close()
        } finally { received.close() }
    }
    override suspend fun close() {
        val operation = synchronized(closeGate) {
            closing ?: run {
                phase.set(TransportConnectionState.Closing)
                val cleanupRoot = SupervisorJob()
                CoroutineScope(cleanupRoot + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        socket.close(); root.cancel(); receive.join(); root.join()
                        sendGate.withLock { phase.set(TransportConnectionState.Closed) }
                    } finally { cleanupRoot.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); operation.await() // Caller cancellation only abandons this wait, not retained cleanup.
    }
    private fun ensureConnected() { check(state == TransportConnectionState.Connected) { "LAN connection unavailable" } }
}
