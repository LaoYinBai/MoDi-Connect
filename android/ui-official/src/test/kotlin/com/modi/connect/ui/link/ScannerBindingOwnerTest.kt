package com.modi.connect.ui.link

import org.junit.Assert.*
import org.junit.Test
import kotlinx.coroutines.*

class ScannerBindingOwnerTest {
    @Test fun `release waits for outstanding barcode frames and refuses new frames`() = runBlocking {
        val owner = ScannerBindingOwner()
        assertTrue(owner.beginFrame())
        owner.requestStop()
        val drained = async(start = CoroutineStart.UNDISPATCHED) { owner.awaitFrames() }
        assertFalse(drained.isCompleted); assertFalse(owner.beginFrame())
        owner.endFrame(); drained.await(); owner.ensureStopped()
    }
    @Test fun `one listener binds once and cleanup only releases its own binding`() {
        val owner = ScannerBindingOwner()
        var bound = 0; var unbound = 0; var other = true
        assertTrue(owner.begin()); assertFalse(owner.begin())
        assertTrue(owner.bind({ unbound++ }) { bound++ })
        owner.requestStop(); owner.ensureStopped(); owner.requestStop()
        assertEquals(1, bound); assertEquals(1, unbound); assertTrue(other); assertFalse(owner.isActive)
    }
    @Test fun `late provider and barcode callbacks cannot reacquire disposed camera`() {
        val owner = ScannerBindingOwner()
        assertTrue(owner.begin()); owner.requestStop()
        assertFalse(owner.bind({ fail("No binding to release") }) { fail("Late camera bind") })
        assertFalse(owner.isActive); assertFalse(owner.begin()); owner.ensureStopped()
    }
    @Test fun `partial bind has cleanup and native cleanup failure remains visible`() {
        val owner = ScannerBindingOwner()
        owner.begin()
        try { owner.bind({ error("unbind failed") }) { error("partial native bind") }; fail() } catch (_: IllegalStateException) { }
        owner.requestStop()
        repeat(2) { try { owner.ensureStopped(); fail() } catch (error: IllegalStateException) { assertEquals("unbind failed", error.message) } }
        assertFalse(owner.isActive)
    }
}
