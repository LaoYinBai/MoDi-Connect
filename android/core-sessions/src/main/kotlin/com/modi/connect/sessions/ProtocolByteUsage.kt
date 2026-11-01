package com.modi.connect.sessions

import com.modi.connect.core.plugins.PluginInstanceId
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.concurrent.atomic.AtomicBoolean

/** Native byte-use implementation. Own cancellation/drain, not shared physical-close authority. */
internal class ProtocolByteUsage(override val ownerId: PluginInstanceId, override val binding: ProtocolSessionBinding,
    override val descriptor: TransportProviderDescriptor, private val wire: ITransportConnection,
    private val current: () -> Boolean, private val releaseOwned: suspend (ProtocolByteUsage) -> Unit) : IProtocolConnectionUsage {
    private val gate = Any()
    private val lifetime = Job()
    private val closing = AtomicBoolean()
    private val reader = AtomicBoolean()
    private val writer = Mutex()
    private var inflight = 0
    private var drained = CompletableDeferred(Unit)
    var releaseOperation: Deferred<Unit>? = null // Access only under the physical owner's gate.
    override val isActive get() = !closing.get() && current()
    val isClosing get() = closing.get()
    fun markClosing() { closing.set(true) }
    fun cancelIo() { markClosing(); lifetime.cancel() }
    suspend fun drain() { synchronized(gate) { drained }.await() }
    private fun enter() = synchronized(gate) {
        check(isActive) { "Protocol byte usage is no longer current" }
        if (inflight++ == 0) drained = CompletableDeferred()
    }
    private fun exit() {
        val signal = synchronized(gate) { if (--inflight == 0) drained else null }
        signal?.complete(Unit)
    }
    private suspend fun <T> owned(body: suspend () -> T): T = coroutineScope {
        val handle = lifetime.invokeOnCompletion { cancel(CancellationException("Protocol byte use ended")) }
        try { ensureActive(); body() } finally { handle.dispose() }
    }
    override suspend fun send(bytes: ByteArray): TransportSendReceipt {
        enter()
        try { return owned { writer.withLock { currentCoroutineContext().ensureActive(); wire.send(bytes) } } }
        finally { exit() }
    }
    override fun receive(): Flow<ByteArray> = flow {
        enter(); var ownsReader = false
        try {
            check(reader.compareAndSet(false, true)) { "Protocol byte usage already has a reader" }; ownsReader = true
            owned { wire.receive().collect { currentCoroutineContext().ensureActive(); emit(it) } }
        } finally { if (ownsReader) reader.set(false); exit() }
    }
    override suspend fun release() = releaseOwned(this)
}
