package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

interface IOwnedSuspendCounter { suspend fun read(): Int }

class AsyncScopedServiceTest {
    @Test fun `returned suspend operation retains inherited child work until it actually ends`() = runBlocking {
        val resume = CompletableDeferred<Unit>()
        val fixture = create {
            CoroutineScope(currentCoroutineContext()).launch(start = CoroutineStart.UNDISPATCHED) {
                withContext(NonCancellable) { resume.await() }
            }
            42
        }
        assertEquals(42, fixture.lease.service.read())
        val release = async(start = CoroutineStart.UNDISPATCHED) { fixture.lease.release() }
        try {
            // A fresh call must already be rejected, even while inherited child work is draining.
            assertTrue(runCatching { fixture.lease.service.read() }.exceptionOrNull() is ServiceAccessException)
            assertNull(withTimeoutOrNull(250) { release.await(); "released before inherited work ended" })
            assertFalse(release.isCompleted); assertEquals(0, fixture.cleanups)
        } finally { resume.complete(Unit) }
        withTimeout(5000) { release.await() }
        fixture.reader.stop(); fixture.owner.stop()
    }

    @Test fun `release drains actual suspend work and rejects late result and cached calls`() = runBlocking {
        supervisorScope {
            val resume = CompletableDeferred<Int>()
            val fixture = create { withContext(NonCancellable) { resume.await() } }
            val cached = fixture.lease.service
            val pending = async(start = CoroutineStart.UNDISPATCHED) { cached.read() }
            val release = async(start = CoroutineStart.UNDISPATCHED) { fixture.lease.release() }
            assertFalse(release.isCompleted); assertEquals(0, fixture.cleanups)
            assertTrue(runCatching { cached.read() }.exceptionOrNull() is ServiceAccessException)
            resume.complete(42)
            assertTrue(runCatching { pending.await() }.exceptionOrNull() is ServiceAccessException)
            withTimeout(5000) { release.await() }
            assertEquals(1, fixture.cleanups)
            fixture.reader.stop(); fixture.owner.stop()
        }
    }

    @Test fun `scope stop cancels actual suspended operation before cleaning its lease`() = runBlocking {
        val entered = CompletableDeferred<Unit>()
        val fixture = create { entered.complete(Unit); awaitCancellation() }
        val pending = async(start = CoroutineStart.UNDISPATCHED) { fixture.lease.service.read() }
        entered.await()
        val stop = async(start = CoroutineStart.UNDISPATCHED) { fixture.reader.stop() }
        withTimeout(5000) {
            assertTrue(runCatching { pending.await() }.exceptionOrNull() is CancellationException)
            stop.await()
        }
        assertEquals(1, fixture.cleanups); fixture.owner.stop()
    }

    @Test fun `immediate suspend result and actual failure are not wrapped`() = runBlocking {
        val fixture = create { 42 }
        assertEquals(42, fixture.lease.service.read())
        fixture.lease.release(); fixture.reader.stop(); fixture.owner.stop()
        val failed = create { throw IOException("actual service error") }
        val error = runCatching { failed.lease.service.read() }.exceptionOrNull()
        assertTrue(error is IOException); assertEquals("actual service error", error?.message)
        failed.lease.release(); failed.reader.stop(); failed.owner.stop()
    }

    private class Fixture {
        val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        lateinit var lease: IServiceLease<IOwnedSuspendCounter>
        var cleanups = 0
    }
    private suspend fun create(read: suspend () -> Int): Fixture {
        val fixture = Fixture(); val registry = ScopedServiceRegistry(); val capability = CapabilityId.parse("test.async-counter")
        val provider = PluginManifest(PluginId.parse("test.async-provider"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")))
        registry.bindPublisher(provider, PluginInstanceId.new(), fixture.owner).publish(capability, IOwnedSuspendCounter::class.java) { context ->
            (context as IServiceBindingContext).resources.defer { fixture.cleanups++; Unit }
            object : IOwnedSuspendCounter { override suspend fun read() = read() }
        }
        val consumer = PluginManifest(PluginId.parse("test.async-consumer"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(capability, "*")))
        fixture.lease = registry.bindConsumer(consumer, PluginInstanceId.new(), fixture.reader).acquire(capability, IOwnedSuspendCounter::class.java)
        return fixture
    }
}
