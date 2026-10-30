package com.modi.connect.audio.pipeline

import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.*
import java.util.concurrent.atomic.AtomicInteger

class PcmCaptureLoopTest {
    @Test fun `interrupted stop retains the worker and next stop joins without repeating native stop`() {
        val source = Source(); val entered = CountDownLatch(1); val complete = CountDownLatch(1)
        val interrupted = CountDownLatch(1)
        val loop = PcmCaptureLoop({ entered.countDown(); check(complete.await(3, TimeUnit.SECONDS)) })
        val stopper = Thread { try { loop.stop() } catch (_: InterruptedException) { interrupted.countDown() } }
        try {
            assertTrue(loop.startSingle(source)); source.pcm.put(ByteArray(1920))
            assertTrue(entered.await(2, TimeUnit.SECONDS)); stopper.start()
            assertTrue(source.stopped.await(2, TimeUnit.SECONDS)); stopper.interrupt()
            assertTrue(interrupted.await(2, TimeUnit.SECONDS)); stopper.join()
            assertEquals(PcmCaptureState.Stopping, loop.state); assertFalse(loop.startSingle(Source()))
            complete.countDown(); loop.stop()
            assertEquals(PcmCaptureState.Stopped, loop.state); assertEquals(1, source.stopCalls.get())
        } finally { complete.countDown(); stopper.interrupt(); stopper.join(); loop.stop() }
    }
    @Test fun `stop waits for the owned callback and rejects replacement until it exits`() {
        val source = Source(); val entered = CountDownLatch(1); val complete = CountDownLatch(1)
        val loop = PcmCaptureLoop({ entered.countDown(); check(complete.await(3, TimeUnit.SECONDS)) })
        val executor = Executors.newSingleThreadExecutor()
        try {
            assertTrue(loop.startSingle(source)); source.pcm.put(ByteArray(1920))
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            val stopping = executor.submit { loop.stop() }
            assertTrue(source.stopped.await(2, TimeUnit.SECONDS))
            assertFalse(stopping.isDone); assertFalse(loop.startSingle(Source()))
            complete.countDown(); stopping.get(2, TimeUnit.SECONDS)
            assertEquals(PcmCaptureState.Stopped, loop.state); assertEquals(1, source.stopCalls.get())
            loop.stop(); assertEquals(1, source.stopCalls.get())
        } finally { complete.countDown(); loop.stop(); executor.shutdownNow() }
    }
    @Test fun `stopping one capture preserves another instance's worker`() {
        val a = Source(); val b = Source(); val first = LinkedBlockingQueue<ByteArray>(); val second = LinkedBlockingQueue<ByteArray>()
        val one = PcmCaptureLoop({ first.put(it.copyOf()) }); val two = PcmCaptureLoop({ second.put(it.copyOf()) })
        try {
            assertTrue(one.startSingle(a)); assertTrue(two.startSingle(b))
            a.pcm.put(ByteArray(1920) { 1 }); b.pcm.put(ByteArray(1920) { 2 })
            assertNotNull(first.poll(2, TimeUnit.SECONDS)); assertNotNull(second.poll(2, TimeUnit.SECONDS))
            one.stop(); b.pcm.put(ByteArray(1920) { 3 })
            assertEquals(3, second.poll(2, TimeUnit.SECONDS)!![0].toInt()); assertEquals(0, b.stopCalls.get())
        } finally { one.stop(); two.stop() }
    }
    @Test fun `mixed PCM matches the frozen mixer without changing frame layout`() {
        val a = Source(); val b = Source(); val frames = LinkedBlockingQueue<ByteArray>()
        val loop = PcmCaptureLoop({ frames.put(it.copyOf()) })
        val mic = ByteArray(1920) { (it * 7).toByte() }; val system = ByteArray(960) { (it * 11).toByte() }
        try {
            assertTrue(loop.startMixed(a, b)); a.pcm.put(mic); b.pcm.put(system)
            assertArrayEquals(com.modi.connect.audio.AudioMixer.mix(mic, system), frames.poll(2, TimeUnit.SECONDS))
        } finally { loop.stop() }
    }
    @Test fun `callback failure is retained locally and explicit stop permits a new generation`() {
        val source = Source(); val failed = CountDownLatch(1)
        val loop = PcmCaptureLoop({ throw IllegalStateException("injected frame failure") }, { _, _ -> failed.countDown() })
        try {
            assertTrue(loop.startSingle(source)); source.pcm.put(ByteArray(1920))
            assertTrue(failed.await(2, TimeUnit.SECONDS)); assertNotNull(loop.failure)
            assertFalse(loop.streaming); assertFalse(loop.startSingle(Source()))
            loop.stop(); assertTrue(loop.startSingle(Source())); assertNull(loop.failure)
        } finally { loop.stop() }
    }
    @Test fun `native stop failure is not reported as a clean stopped owner`() {
        val source = Source().apply { failStop = true }; val loop = PcmCaptureLoop({})
        assertTrue(loop.startSingle(source))
        assertTrue(runCatching { loop.stop() }.isFailure)
        assertEquals(PcmCaptureState.StopFailed, loop.state)
        assertFalse(loop.startSingle(Source()))
        assertTrue(runCatching { loop.stop() }.isFailure)
    }
    @Test fun `watchdog keeps the existing threshold and reapplies gain after restart`() {
        val output = LinkedBlockingQueue<ByteArray>(); val gain = AtomicInteger()
        val source = object : Source() {
            private var empty = 0
            override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
                if (empty++ < 15) return 0
                return super.readFrame(buffer, offset, count)
            }
            override fun restart(): Boolean { pcm.offer(ByteArray(1920)); return true }
            override fun reapplyGain() { gain.incrementAndGet() }
        }
        val loop = PcmCaptureLoop({ output.put(it.copyOf()) })
        try {
            assertTrue(loop.startSingle(source)); assertNotNull(output.poll(2, TimeUnit.SECONDS))
            assertEquals(1, gain.get())
        } finally { loop.stop() }
    }
    private open class Source : IPcmCaptureSource {
        val pcm = LinkedBlockingQueue<ByteArray>()
        val stopped = CountDownLatch(1); val stopCalls = AtomicInteger()
        var failStop = false
        override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
            val bytes = pcm.take(); bytes.copyInto(buffer, offset); return bytes.size
        }
        override fun warmup() = Unit
        override fun restart() = false
        override fun reapplyGain() = Unit
        override fun stop() { stopCalls.incrementAndGet(); pcm.offer(ByteArray(0)); stopped.countDown(); if (failStop) error("injected stop failure") }
    }
}
