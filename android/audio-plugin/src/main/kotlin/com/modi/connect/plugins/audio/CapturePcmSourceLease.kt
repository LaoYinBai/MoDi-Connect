package com.modi.connect.plugins.audio

import com.modi.connect.audio.pipeline.IPcmCaptureSource
import com.modi.connect.audio.pipeline.PcmCaptureLoop
import com.modi.connect.core.plugins.IServiceLease
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.concurrent.atomic.AtomicBoolean

/** Audio-internal native port, not a Runtime or transport dependency. Each object is a distinct usage. */
interface IAudioCaptureInput : IPcmCaptureSource {
    fun prepare(): Boolean
    fun start(): Boolean
    fun release()
}

/** Lazy, one-shot PCM usage. Native inputs are released even on partial startup or collection cancellation.
 * The worker's reused buffer is copied before enqueueing. A bounded live queue drops oldest frames.
 */
class CapturePcmSourceLease(inputs: List<IAudioCaptureInput>, diagnostic: (String, String) -> Unit = { _, _ -> }, private val configuredRoute: Int = 1) : IServiceLease<IAudioPcmSource> {
    private val inputs = inputs.toList().also { list ->
        require(list.size in 1..2 && list.indices.none { i -> (0 until i).any { j -> list[i] === list[j] } })
    }
    init { require(configuredRoute in 1..4) }
    private val ready = CompletableDeferred<Unit>()
    private val lifecycle = Mutex()
    private val gate = Any()
    private val collected = AtomicBoolean(false)
    private val pcm = Channel<ByteArray>(64, BufferOverflow.DROP_OLDEST)
    private val worker = PcmCaptureLoop({ frame -> pcm.trySend(frame.copyOf()) }, diagnostic)
    private var closing: Deferred<Unit>? = null
    private var released = false
    override val service: IAudioPcmSource = object : IAudioPcmSource {
        override val route get() = configuredRoute
        override suspend fun awaitReady() { ready.await() }
        override fun frames(): Flow<ByteArray> = flow {
            check(collected.compareAndSet(false, true)) { "PCM usage permits one collector" }
            var failure: Throwable? = null
            try {
                withContext(Dispatchers.IO) {
                    lifecycle.withLock {
                        check(!released && synchronized(gate) { closing == null }) { "PCM usage is released or closing" }
                        inputs.forEach { currentCoroutineContext().ensureActive(); check(it.prepare()) { "Capture input preparation failed" } }
                        inputs.forEach { currentCoroutineContext().ensureActive(); check(it.start()) { "Capture input start failed" } }
                        currentCoroutineContext().ensureActive()
                        check(if (inputs.size == 1) worker.startSingle(inputs[0]) else worker.startMixed(inputs[0], inputs[1]))
                        ready.complete(Unit)
                        worker.completion.whenComplete { _, error -> pcm.close(error) }
                    }
                }
                for (frame in pcm) emit(frame)
            } catch (error: Throwable) { ready.completeExceptionally(error); failure = error; throw error }
            finally {
                withContext(NonCancellable) {
                    try { release() } catch (cleanup: Throwable) {
                        if (failure != null) failure.addSuppressed(cleanup) else throw cleanup
                    }
                }
            }
        }
    }
    override suspend fun release() {
        val operation = synchronized(gate) {
            closing ?: run {
                val job = SupervisorJob()
                CoroutineScope(job + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        lifecycle.withLock {
                            released = true; ready.completeExceptionally(CancellationException("PCM usage stopped"))
                            val failures = mutableListOf<Throwable>()
                            try { worker.stop() } catch (error: Exception) { failures.add(error) }
                            inputs.forEach { try { it.release() } catch (error: Exception) { failures.add(error) } }
                            pcm.cancel()
                            if (failures.isNotEmpty()) throw failures.first().apply { failures.drop(1).forEach(::addSuppressed) }
                        }
                    } finally { job.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); operation.await()
    }
}
