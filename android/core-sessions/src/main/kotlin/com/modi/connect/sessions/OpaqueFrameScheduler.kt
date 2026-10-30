package com.modi.connect.sessions

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import java.util.ArrayDeque
import java.util.UUID

data class FrameLaneKey(val session: SessionId, val owner: BusinessInstanceId, val channel: ChannelId, val generation: ExecutionGeneration)

/** Already encoded opaque frames only, not protocol framing or Channel authorization.
 * One connection owns one pump; business cancellation never cancels an in-flight shared physical write.
 * Physical resource owner separately interrupts stuck I/O when revoking the whole connection. */
class OpaqueFrameScheduler(private val connection: ITransportConnection, private val totalBudgetBytes: Int, private val perLaneBudgetBytes: Int) {
    init { require(totalBudgetBytes in 1..67108864 && perLaneBudgetBytes in 1..totalBudgetBytes) }
    private val gate = Any()
    private val root = SupervisorJob()
    private val signal = Channel<Unit>(Channel.CONFLATED)
    private val generations = mutableMapOf<Triple<SessionId, BusinessInstanceId, ChannelId>, Long>()
    private val lanes = linkedMapOf<FrameLaneKey, Lane>()
    private val order = mutableListOf<Lane>()
    private var last: Lane? = null
    private var reserved = 0
    private var stopping = false
    private var closing: Deferred<Unit>? = null
    private var failed: Exception? = null
    val failure: Exception? get() = synchronized(gate) { failed }
    private val pump = CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) { pumpCore() }
    init { pump.start() }
    fun openLane(key: FrameLaneKey): Lane = synchronized(gate) {
        require(key.session.value.isNotBlank() && key.owner.value != UUID(0, 0) && key.channel.value.isNotBlank() && key.channel.value.none(Char::isISOControl) && key.generation.value > 0)
        val history = Triple(key.session, key.owner, key.channel)
        check(!stopping && lanes.size < 64 && key !in lanes && key.generation.value > (generations[history] ?: 0) &&
            order.none { Triple(it.key.session, it.key.owner, it.key.channel) == history } && (history in generations || generations.size < 256)) {
            "Stopped scheduler, unresolved prior generation or lane budget exceeded"
        }
        Lane(key).also { lanes[key] = it; order.add(it); generations[history] = key.generation.value }
    }
    suspend fun openOwnedLane(resources: IResourceScope, key: FrameLaneKey): Lane {
        val lane = openLane(key)
        try { resources.defer { lane.close() }; return lane }
        catch (registration: Exception) {
            withContext(NonCancellable) { try { lane.close() } catch (cleanup: Exception) { registration.addSuppressed(cleanup) } }
            throw registration
        }
    }
    internal data class FrameResult(val receipt: TransportSendReceipt?, val error: Exception?)
    internal class Frame(val bytes: ByteArray, val caller: Job?) { val completion = CompletableDeferred<FrameResult>() }
    inner class Lane internal constructor(val key: FrameLaneKey) {
        internal val queue = ArrayDeque<Frame>()
        internal val closed = CompletableDeferred<Unit>()
        internal var closing = false
        internal var inflight = false
        internal var reserved = 0
        suspend fun send(encodedFrame: ByteArray): TransportSendReceipt {
            currentCoroutineContext().ensureActive()
            require(encodedFrame.isNotEmpty() && encodedFrame.size <= connection.descriptor.maximumSendBytes)
            val caller = currentCoroutineContext()[Job]
            val frame = synchronized(gate) {
                check(!closing && !stopping && queue.size < 256 && encodedFrame.size <= perLaneBudgetBytes - reserved && encodedFrame.size <= totalBudgetBytes - this@OpaqueFrameScheduler.reserved) {
                    "Lane unavailable or bounded frame budget exceeded"
                }
                Frame(encodedFrame.copyOf(), caller).also {
                    reserved += it.bytes.size; this@OpaqueFrameScheduler.reserved += it.bytes.size; queue.addLast(it); signal.trySend(Unit)
                }
            }
            val result = frame.completion.await()
            result.error?.let { throw it }
            return checkNotNull(result.receipt)
        }
        suspend fun close() { synchronized(gate) { stopLane(this) }; closed.await() }
    }
    private fun stopLane(lane: Lane) {
        lane.closing = true
        while (lane.queue.isNotEmpty()) {
            val frame = lane.queue.removeFirst(); lane.reserved -= frame.bytes.size; reserved -= frame.bytes.size
            frame.completion.complete(FrameResult(null, failed ?: CancellationException("Lane owner stopped")))
        }
        completeLane(lane)
    }
    private fun completeLane(lane: Lane) {
        if (!lane.closing || lane.inflight) return
        lanes.remove(lane.key); order.remove(lane); lane.closed.complete(Unit)
    }
    private suspend fun pumpCore() {
        for (wake in signal) {
            val selected = synchronized(gate) {
                if (stopping) return
                val start = if (last == null) 0 else (order.indexOf(last) + 1) % maxOf(1, order.size)
                var selected: Pair<Lane, Frame>? = null
                for (offset in order.indices) {
                    val lane = order[(start + offset) % order.size]
                    if (lane.closing || lane.queue.isEmpty()) continue
                    lane.inflight = true; last = lane; selected = lane to lane.queue.removeFirst(); break
                }
                if (order.any { it.queue.isNotEmpty() }) signal.trySend(Unit)
                selected
            } ?: continue
            val (lane, frame) = selected
            val result = if (frame.caller?.isActive == false) FrameResult(null, CancellationException("Queued caller cancelled")) else try {
                val receipt = connection.send(frame.bytes)
                check(receipt.bytesTransferred == frame.bytes.size) { "Incomplete local transfer" }
                FrameResult(receipt, null)
            } catch (error: Exception) {
                synchronized(gate) { failed = error; stopping = true; order.toList().forEach(::stopLane) }
                FrameResult(null, error)
            }
            synchronized(gate) {
                lane.inflight = false; lane.reserved -= frame.bytes.size; reserved -= frame.bytes.size
                frame.completion.complete(result); completeLane(lane)
                if (stopping) return
            }
        }
    }
    internal fun beginClose(): Deferred<Unit> {
        val operation = synchronized(gate) {
            closing ?: run {
                stopping = true; order.toList().forEach(::stopLane); signal.trySend(Unit)
                val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try { pump.await(); signal.close(); root.complete(); root.join() }
                    finally { cleanup.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); return operation
    }
    suspend fun close() { beginClose().await() }
}
