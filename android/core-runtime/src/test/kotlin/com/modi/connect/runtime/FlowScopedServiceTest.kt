package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

interface IOwnedFlowCounter { fun read(): Flow<Int> }

class FlowScopedServiceTest {
    @Test fun `plugin reports cleanup failure using only SDK defer and a normal exception`() = runBlocking {
        val fixture = create(failCleanup = true) { flowOf(42) }
        assertEquals(listOf(42), fixture.lease.service.read().toList())
        assertTrue(runCatching { fixture.lease.release() }.isFailure)
        assertTrue(runCatching { fixture.reader.stop() }.isFailure)
        assertEquals(ResourceScopeState.Failed, fixture.reader.state)
        assertTrue(runCatching { fixture.owner.stop() }.isFailure)
    }
    @Test fun `stream factory is cold and cached flow rejects collection after release`() = runBlocking {
        var starts = 0
        val fixture = create { starts++; flowOf(42) }
        val cached = fixture.lease.service.read()
        assertEquals(0, starts)
        assertEquals(listOf(42), cached.toList()); assertEquals(1, starts)
        fixture.lease.release()
        assertTrue(runCatching { cached.toList() }.exceptionOrNull() is ServiceAccessException)
        assertEquals(1, starts); fixture.reader.stop(); fixture.owner.stop()
    }

    @Test fun `release cancels collector but waits for actual finally cleanup`() = runBlocking {
        val entered = CompletableDeferred<Unit>(); val cleaning = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        val fixture = create { flow {
            try { emit(42); entered.complete(Unit); awaitCancellation() }
            finally { cleaning.complete(Unit); withContext(NonCancellable) { finish.await() } }
        } }
        val read = async(start = CoroutineStart.UNDISPATCHED) { fixture.lease.service.read().collect() }
        entered.await()
        val release = async(start = CoroutineStart.UNDISPATCHED) { fixture.lease.release() }
        withTimeout(5000) { cleaning.await() }
        try { assertFalse(release.isCompleted); assertEquals(0, fixture.cleanups) }
        finally { finish.complete(Unit) }
        assertTrue(runCatching { read.await() }.exceptionOrNull() is CancellationException)
        withTimeout(5000) { release.await() }
        assertEquals(1, fixture.cleanups); fixture.reader.stop(); fixture.owner.stop()
    }

    @Test fun `reported owned cleanup failure stays failed instead of authorizing restart`() = runBlocking {
        val fixture = create { flow { try { emit(42) } finally { throw OwnedCleanupException(listOf(IOException("cleanup failed"))) } } }
        assertTrue(runCatching { fixture.lease.service.read().toList() }.exceptionOrNull() is OwnedCleanupException)
        assertTrue(runCatching { fixture.lease.release() }.exceptionOrNull() is OwnedCleanupException)
        assertTrue(runCatching { fixture.reader.stop() }.exceptionOrNull() is OwnedCleanupException)
        assertEquals(ResourceScopeState.Failed, fixture.reader.state)
        assertTrue(runCatching { fixture.owner.stop() }.exceptionOrNull() is OwnedCleanupException)
    }

    @Test fun `ordinary stream IO failure propagates but does not pretend resource cleanup failed`() = runBlocking {
        val fixture = create { flow { throw IOException("source failed") } }
        assertTrue(runCatching { fixture.lease.service.read().toList() }.exceptionOrNull() is IOException)
        fixture.lease.release(); fixture.reader.stop(); fixture.owner.stop()
        assertEquals(1, fixture.cleanups)
    }

    private class Fixture {
        val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        lateinit var lease: IServiceLease<IOwnedFlowCounter>
        var cleanups = 0
    }
    private suspend fun create(failCleanup: Boolean = false, read: () -> Flow<Int>): Fixture {
        val fixture = Fixture(); val registry = ScopedServiceRegistry(); val cap = CapabilityId.parse("test.sequence")
        val provider = PluginManifest(PluginId.parse("test.stream-provider"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(cap, "0.1.0")))
        registry.bindPublisher(provider, PluginInstanceId.new(), fixture.owner).publish(cap, IOwnedFlowCounter::class.java) { context ->
            (context as IServiceBindingContext).resources.defer {
                if (failCleanup) throw IOException("SDK-registered resource cleanup failed")
                fixture.cleanups++; Unit
            }
            object : IOwnedFlowCounter { override fun read() = read() }
        }
        val consumer = PluginManifest(PluginId.parse("test.stream-consumer"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(cap, "*")))
        fixture.lease = registry.bindConsumer(consumer, PluginInstanceId.new(), fixture.reader).acquire(cap, IOwnedFlowCounter::class.java)
        return fixture
    }
}
