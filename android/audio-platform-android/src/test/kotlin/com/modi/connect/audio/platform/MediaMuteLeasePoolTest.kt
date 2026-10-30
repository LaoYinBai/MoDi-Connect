package com.modi.connect.audio.platform

import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class MediaMuteLeasePoolTest {
    @Test fun `released or foreign usage cannot enforce mute even if another capture is active`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val a = pool.acquire(1000); val b = pool.acquire(1001)
        assertTrue(a.release()); volume.current = 6
        assertFalse(a.enforceMute()); assertEquals(6, volume.current)
        assertTrue(b.enforceMute()); assertEquals(0, volume.current)
        assertTrue(b.release()); volume.current = 7
        assertFalse(b.enforceMute()); assertEquals(7, volume.current)
    }
    @Test fun `last restore is serialized after an already running mute enforcement`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val lease = pool.acquire(1000); volume.current = 6
        val entered = CountDownLatch(1); val complete = CountDownLatch(1); val releasing = CountDownLatch(1)
        volume.beforeSet = { value -> if (value == 0) { entered.countDown(); check(complete.await(3, TimeUnit.SECONDS)) } }
        val executor = Executors.newFixedThreadPool(2)
        try {
            val mute = executor.submit<Boolean> { lease.enforceMute() }
            assertTrue(entered.await(2, TimeUnit.SECONDS))
            val release = executor.submit<Boolean> { releasing.countDown(); lease.release() }
            assertTrue(releasing.await(2, TimeUnit.SECONDS))
            assertTrue(runCatching { release.get(50, TimeUnit.MILLISECONDS) }.exceptionOrNull() is java.util.concurrent.TimeoutException)
            complete.countDown(); assertTrue(mute.get(2, TimeUnit.SECONDS)); assertTrue(release.get(2, TimeUnit.SECONDS))
            assertEquals(9, volume.current); assertNull(storage.value)
        } finally { complete.countDown(); executor.shutdownNow() }
    }
    @Test fun `one capture stopping never restores another capture's system volume`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val first = pool.acquire(1000); val second = pool.acquire(1001)
        assertEquals(9, storage.value!!.originalVolume); assertEquals(1, storage.writes)
        assertTrue(first.release()); assertEquals(0, volume.current); assertNotNull(storage.value)
        assertTrue(second.active); assertTrue(second.release())
        assertEquals(9, volume.current); assertNull(storage.value)
        assertEquals(listOf(0, 9), volume.changes)
    }
    @Test fun `duplicate release cannot close someone else's usage`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val first = pool.acquire(1000); val second = pool.acquire(1001)
        assertTrue(first.release()); assertTrue(first.release())
        assertFalse(first.active); assertTrue(second.active); assertEquals(0, volume.current)
        assertTrue(second.release()); assertTrue(second.release()); assertEquals(listOf(0, 9), volume.changes)
    }
    @Test fun `failed last cleanup retains ownership and refuses a new generation`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val lease = pool.acquire(1000); storage.failClear = true
        assertFalse(lease.release()); assertFalse(lease.active); assertNotNull(storage.value)
        assertTrue(runCatching { pool.acquire(1001) }.isFailure)
        storage.failClear = false
        assertTrue(lease.release()); assertNull(storage.value)
        assertTrue(pool.acquire(1002).release())
    }
    @Test fun `recovery callers cannot restore an active capture's volume`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val lease = pool.acquire(1000)
        assertEquals(MuteReconcileResult.NONE, pool.reconcileOnColdStart(1001))
        assertFalse(pool.restoreIfIdle()); assertEquals(0, volume.current)
        assertTrue(lease.release()); assertTrue(pool.restoreIfIdle())
    }
    @Test fun `an orphan ledger must be reconciled instead of overwritten`() {
        val storage = Storage().apply { value = MuteLedger(true, 12, 1000) }
        val volume = Volume().apply { current = 0 }; val pool = MediaMuteLeasePool(storage, volume)
        assertTrue(runCatching { pool.acquire(1001) }.isFailure); assertEquals(12, storage.value!!.originalVolume)
        assertEquals(MuteReconcileResult.RESTORED, pool.reconcileOnColdStart(1002))
        assertEquals(12, volume.current); assertTrue(pool.acquire(1003).release()); assertEquals(12, volume.current)
    }
    @Test fun `failed durable write cannot mute or grant a usage`() {
        val storage = Storage().apply { failWrite = true }; val volume = Volume()
        assertTrue(runCatching { MediaMuteLeasePool(storage, volume).acquire(1000) }.isFailure)
        assertEquals(9, volume.current); assertNull(storage.value)
    }
    @Test fun `concurrent users capture original volume exactly once and restore after last release`() {
        val storage = Storage(); val volume = Volume(); val pool = MediaMuteLeasePool(storage, volume)
        val executor = Executors.newFixedThreadPool(8)
        val acquired = CountDownLatch(8)
        try {
            val tasks = (0 until 8).map { executor.submit<Boolean> {
                val lease = pool.acquire(1000)
                acquired.countDown(); check(acquired.await(3, TimeUnit.SECONDS))
                lease.release()
            } }
            tasks.forEach { assertTrue(it.get(5, TimeUnit.SECONDS)) }
            assertEquals(1, storage.writes); assertEquals(listOf(0, 9), volume.changes); assertNull(storage.value)
        } finally { executor.shutdownNow() }
    }
    private class Storage : MuteLedgerStorage {
        var value: MuteLedger? = null; var writes = 0; var failClear = false; var failWrite = false
        override fun read() = value
        override fun write(ledger: MuteLedger): Boolean { if (failWrite) return false; value = ledger; writes++; return true }
        override fun clear(): Boolean { if (failClear) return false; value = null; return true }
    }
    private class Volume : MediaVolumeController {
        override var current = 9
        override val maximum = 15
        val changes = mutableListOf<Int>()
        var beforeSet: ((Int) -> Unit)? = null
        override fun set(value: Int) { beforeSet?.invoke(value); current = value; changes.add(value) }
    }
}
