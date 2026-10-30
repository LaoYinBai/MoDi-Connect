package com.modi.connect.transports.bluetooth

import com.modi.connect.core.plugins.ConnectionId
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Owns one RFCOMM stream. No application framing, device identity or shared transport state. */
internal class BluetoothStreamConnection(private val socket: IBluetoothSocket, override val descriptor: TransportProviderDescriptor,
    private val released: (BluetoothStreamConnection) -> Unit = {}) : ITransportConnection {
    override val id = ConnectionId.new()
    private val phase = AtomicReference(TransportConnectionState.Connected)
    override val state get() = phase.get()
    private val root = SupervisorJob()
    private val scope = CoroutineScope(root + Dispatchers.IO)
    private val received = Channel<ByteArray>(64)
    private val reading = AtomicBoolean(false)
    private val sendGate = Mutex()
    private val closeGate = Any()
    private var closing: Deferred<Unit>? = null
    private val receiver = scope.launch(start = CoroutineStart.LAZY) { readCore() }
    init { receiver.start() }
    override suspend fun send(payload: ByteArray): TransportSendReceipt {
        require(payload.size <= descriptor.maximumSendBytes); currentCoroutineContext().ensureActive(); ensureConnected()
        return sendGate.withLock {
            ensureConnected()
            suspendCancellableCoroutine { continuation ->
                val writing = scope.launch {
                    try {
                        ensureConnected(); socket.output.write(payload); ensureConnected()
                        continuation.resume(TransportSendReceipt(payload.size))
                    } catch (error: Exception) {
                        // A partial byte-stream write cannot safely be resumed with a new message.
                        requestClose(); continuation.resumeWithException(error)
                    }
                }
                writing.invokeOnCompletion { error -> if (error != null) continuation.cancel(error) }
                // Closing the owned socket interrupts a blocked Java write; no other stream is affected.
                continuation.invokeOnCancellation { requestClose() }
            }
        }
    }
    override fun receive(): Flow<ByteArray> = flow {
        check(reading.compareAndSet(false, true)) { "One reader owns this physical Bluetooth stream" }
        try { for (chunk in received) emit(chunk) } finally { reading.set(false) }
        if (state != TransportConnectionState.Connected) close()
    }
    private suspend fun readCore() {
        try {
            val input = socket.input; val buffer = ByteArray(16384)
            while (root.isActive) {
                val count = input.read(buffer)
                if (count < 0) { requestClose(); break }
                if (count > 0) received.send(buffer.copyOf(count)) // Ordered bounded backpressure, never UDP-style drops.
            }
        } catch (error: Exception) {
            if (phase.compareAndSet(TransportConnectionState.Connected, TransportConnectionState.Failed)) {
                received.close(error); requestClose()
            }
        } finally { received.close() }
    }
    private fun requestClose(): Deferred<Unit> = synchronized(closeGate) {
        closing ?: run {
            phase.set(TransportConnectionState.Closing); val cleanup = SupervisorJob()
            CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                try {
                    socket.close(); root.cancel(); root.join()
                    sendGate.withLock { phase.set(TransportConnectionState.Closed); released(this@BluetoothStreamConnection) }
                } finally { cleanup.complete() }
            }.also { closing = it; it.start() }
        }
    }
    override suspend fun close() { requestClose().await() }
    private fun ensureConnected() { check(state == TransportConnectionState.Connected) { "Bluetooth stream unavailable" } }
}
