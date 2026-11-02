package com.modi.connect.plugins.audio

import com.modi.connect.audio.pipeline.IPcmCaptureSource
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class CapturePcmSourceLeaseTest {
    @Test fun `readiness waits for native startup and cancelled late preparation cannot start input`() = runBlocking { withTimeout(5000) {
        val input = Input().apply { prepareEntered = CountDownLatch(1); prepareGate = CountDownLatch(1) }
        val lease = CapturePcmSourceLease(listOf(input)); val ready = async { runCatching { lease.service.awaitReady() } }
        val collecting = launch { runCatching { lease.service.frames().collect() } }
        try {
            assertTrue(withContext(Dispatchers.IO) { input.prepareEntered!!.await(3, TimeUnit.SECONDS) }); assertFalse(ready.isCompleted)
            collecting.cancel(); input.prepareGate!!.countDown(); collecting.join()
            assertEquals(0, input.starts.get()); assertTrue(ready.await().isFailure)
        } finally { input.prepareGate!!.countDown(); collecting.cancelAndJoin(); lease.release() }
    } }
    @Test fun `construction and unused release do not start capture`() = runBlocking {
        val input = Input(); val lease = CapturePcmSourceLease(listOf(input))
        assertEquals(0, input.starts.get()); lease.release(); lease.release()
        assertEquals(0, input.starts.get()); assertEquals(1, input.releases.get())
    }
    @Test fun `one source closes only its own capture and snapshots reusable worker buffers`() = runBlocking {
        val a = Input(); val b = Input(); val left = CapturePcmSourceLease(listOf(a)); val right = CapturePcmSourceLease(listOf(b))
        val qa = Channel<ByteArray>(8); val qb = Channel<ByteArray>(8)
        val ja = launch { left.service.frames().collect { qa.send(it) } }; val jb = launch { right.service.frames().collect { qb.send(it) } }
        a.frames.put(1); b.frames.put(2)
        val first = withTimeout(3000) { qa.receive() }; assertEquals(1, first[0].toInt())
        withTimeout(3000) { qb.receive() }; a.frames.put(3); withTimeout(3000) { qa.receive() }
        assertEquals(1, first[0].toInt())
        ja.cancelAndJoin(); assertEquals(1, a.releases.get()); assertEquals(0, b.releases.get())
        b.frames.put(4); assertEquals(4, withTimeout(3000) { qb.receive() }[0].toInt()); jb.cancelAndJoin()
        left.release(); right.release(); assertEquals(1, b.releases.get())
    }
    @Test fun `invalid PCM length ends collection with a visible failure and releases input`() = runBlocking {
        val input = Input(); val lease = CapturePcmSourceLease(listOf(input)); input.frames.put(-1)
        val failure = runCatching { withTimeout(3000) { lease.service.frames().collect() } }.exceptionOrNull()
        assertTrue(failure is IllegalArgumentException); assertEquals(1, input.releases.get())
        lease.release()
    }
    @Test fun `start failure releases all prepared native inputs`() = runBlocking {
        val a = Input(); val b = Input().apply { startAllowed = false }; val lease = CapturePcmSourceLease(listOf(a, b))
        assertNotNull(runCatching { lease.service.frames().collect() }.exceptionOrNull())
        assertEquals(1, a.releases.get()); assertEquals(1, b.releases.get()); lease.release()
    }
    @Test fun `failed native cleanup is retained and collection cannot restart`() = runBlocking {
        val input = Input().apply { releaseFails = true }; val lease = CapturePcmSourceLease(listOf(input))
        assertNotNull(runCatching { lease.release() }.exceptionOrNull())
        assertNotNull(runCatching { lease.release() }.exceptionOrNull()); assertEquals(1, input.releases.get())
        assertNotNull(runCatching { lease.service.frames().collect() }.exceptionOrNull())
    }
    @Test fun `cancelled release waiter does not cancel native cleanup or report it finished`() = runBlocking {
        val input = Input().apply { releaseEntered = CountDownLatch(1); releaseGate = CountDownLatch(1) }
        val lease = CapturePcmSourceLease(listOf(input)); val first = launch { lease.release() }
        try {
            assertTrue(withContext(Dispatchers.IO) { input.releaseEntered!!.await(3, TimeUnit.SECONDS) })
            first.cancelAndJoin()
            val next = async { lease.release() }; yield(); assertFalse(next.isCompleted)
            input.releaseGate!!.countDown(); withTimeout(3000) { next.await() }
            assertEquals(1, input.releases.get())
        } finally { input.releaseGate!!.countDown(); lease.release() }
    }
    private class Input : IAudioCaptureInput {
        val frames = LinkedBlockingQueue<Int>(); val starts = AtomicInteger(); val releases = AtomicInteger()
        @Volatile private var stopped = false
        var startAllowed = true; var releaseFails = false
        var releaseEntered: CountDownLatch? = null; var releaseGate: CountDownLatch? = null
        var prepareEntered: CountDownLatch? = null; var prepareGate: CountDownLatch? = null
        override fun prepare(): Boolean { prepareEntered?.countDown(); check(prepareGate?.await(3, TimeUnit.SECONDS) != false); return true }
        override fun start(): Boolean { starts.incrementAndGet(); return startAllowed }
        override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
            val value = frames.poll(50, TimeUnit.MILLISECONDS) ?: return 0
            if (stopped) return 0
            if (value < 0) return -1
            buffer.fill(value.toByte(), offset, offset + count); return count
        }
        override fun warmup() { }
        override fun restart() = false
        override fun reapplyGain() { }
        override fun stop() { stopped = true; frames.offer(0) }
        override fun release() {
            releases.incrementAndGet(); stop(); releaseEntered?.countDown()
            check(releaseGate?.await(5, TimeUnit.SECONDS) != false)
            if (releaseFails) error("Controlled capture cleanup failure")
        }
    }
}
