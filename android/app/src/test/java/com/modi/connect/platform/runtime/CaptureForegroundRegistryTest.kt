package com.modi.connect.platform.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class CaptureForegroundRegistryTest {
    private fun request() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.Local, ExecutionGeneration.from(1))
    @Test fun `shared foreground service keeps other owner and applies only remaining types`() = runBlocking { withTimeout(5000) {
        val host = Host(); val a = CaptureForegroundRegistry.register(request(), 1, { true }, { }); val b = CaptureForegroundRegistry.register(request(), 2, { true }, { })
        try {
            a.launch { }; b.launch { }; CaptureForegroundRegistry.attach(a.id, host); CaptureForegroundRegistry.attach(b.id, host)
            a.awaitReady(); b.awaitReady(); assertEquals(3, host.mask)
            a.close(); assertEquals(2, host.mask); assertFalse(host.finished)
            CaptureForegroundRegistry.attach(java.util.UUID.randomUUID(), host); assertEquals(2, host.mask); assertFalse(host.finished)
            b.close(); assertTrue(host.finished); assertTrue(host.destroyed.isCompleted)
        } finally { host.destroy(); a.close(); b.close() }
    } }
    @Test fun `Stop waits for late service start and never grants revoked request`() = runBlocking { withTimeout(5000) {
        val host = Host(); val lease = CaptureForegroundRegistry.register(request(), 1, { true }, { })
        try {
            lease.launch { }; val closing = async { lease.close() }; delay(50); assertFalse(closing.isCompleted)
            CaptureForegroundRegistry.attach(lease.id, host); closing.await()
            assertTrue(runCatching { lease.awaitReady() }.isFailure); assertEquals(0, host.mask); assertTrue(host.finished)
        } finally { host.destroy(); lease.close() }
    } }
    @Test fun `last owner cannot start replacement before actual destruction`() = runBlocking { withTimeout(5000) {
        val host = Host(false); val lease = CaptureForegroundRegistry.register(request(), 1, { true }, { })
        try {
            lease.launch { }; CaptureForegroundRegistry.attach(lease.id, host); lease.awaitReady()
            val closing = async { lease.close() }; delay(50); assertTrue(host.finished); assertFalse(closing.isCompleted)
            assertTrue(runCatching { CaptureForegroundRegistry.register(request(), 1, { true }, { }) }.isFailure)
            host.destroy(); closing.await(); CaptureForegroundRegistry.refresh(host) // Late terminal callback cannot poison the next request.
        } finally { host.destroy(); lease.close() }
        val replacement = CaptureForegroundRegistry.register(request(), 1, { true }, { }); replacement.close()
        assertTrue(runCatching { replacement.launch { error("Must not execute") } }.isFailure)
    } }
    @Test fun `foreground permission failure never reports Ready or stops another valid owner`() = runBlocking { withTimeout(5000) {
        val host = Host(failProjection = true)
        val a = CaptureForegroundRegistry.register(request(), 1, { true }, { }); val b = CaptureForegroundRegistry.register(request(), 2, { true }, { })
        try {
            a.launch { }; b.launch { }; CaptureForegroundRegistry.attach(a.id, host); a.awaitReady()
            assertTrue(runCatching { CaptureForegroundRegistry.attach(b.id, host) }.exceptionOrNull() is SecurityException)
            assertTrue(runCatching { b.awaitReady() }.exceptionOrNull() is SecurityException)
            b.close(); assertEquals(1, host.mask); assertFalse(host.finished)
            a.close(); assertTrue(host.finished)
        } finally { host.destroy(); a.close(); b.close() }
    } }
    private class Host(private val autoDestroy: Boolean = true, private val failProjection: Boolean = false) : CaptureForegroundRegistry.Host {
        override val destroyed = CompletableDeferred<Unit>()
        var mask = 0; var finished = false
        override fun applyTypes(mask: Int) { check(!destroyed.isCompleted); if (failProjection && mask and 2 != 0) throw SecurityException("Controlled permission denial"); this.mask = mask }
        override fun finish() { finished = true; if (autoDestroy) destroy() }
        override suspend fun refresh() = CaptureForegroundRegistry.refresh(this)
        fun destroy() { if (destroyed.complete(Unit)) CaptureForegroundRegistry.destroyed(this) }
    }
}
