package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

interface IAsyncFactoryCounter { fun read(): Int }
class AsyncServiceFactoryTest {
    private val capability = CapabilityId.parse("test.async-factory")
    private fun provider() = PluginManifest(PluginId.parse("test.async-provider"), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService),
        providedServices = listOf(ProvidedService(capability, "0.1.0")))
    private fun consumer() = PluginManifest(PluginId.parse("test.async-consumer"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business),
        serviceDependencies = listOf(ServiceDependency(capability, "^0.1.0")))
    private fun implementation() = object : IAsyncFactoryCounter { override fun read() = 42 }
    @Test fun `factory is lazy and pending creation neither blocks registry nor escapes early`() = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); var calls = 0; var cleanups = 0; val reader = PluginInstanceId.new()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publishAsyncFactory(capability, IAsyncFactoryCounter::class.java) { context ->
            calls++; context.resources.defer { cleanups++; Unit }
            if (context.instanceId == reader) { entered.complete(Unit); finish.await() }; implementation()
        }
        assertEquals(0, calls)
        val first = async { registry.bindConsumer(consumer(), reader, a).acquire(capability, IAsyncFactoryCounter::class.java) }
        entered.await(); assertFalse(first.isCompleted)
        val second = registry.bindConsumer(consumer(), PluginInstanceId.new(), b).acquire(capability, IAsyncFactoryCounter::class.java)
        assertEquals(42, second.service.read()); finish.complete(Unit); val one = first.await()
        one.release(); assertEquals(1, cleanups); assertEquals(42, second.service.read())
        second.release(); a.stop(); b.stop(); owner.stop(); assertEquals(2, cleanups)
    } }
    @Test fun `consumer stop cancels creation and waits actual binding cleanup`() = stopping(false)
    @Test fun `provider stop cancels creation and waits actual binding cleanup`() = stopping(true)
    private fun stopping(stopProvider: Boolean) = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val entered = CompletableDeferred<Unit>(); val cleanup = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publishAsyncFactory(capability, IAsyncFactoryCounter::class.java) { context ->
            context.resources.defer { cleanup.complete(Unit); finish.await() }; entered.complete(Unit); awaitCancellation()
        }
        val acquiring = async { registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(capability, IAsyncFactoryCounter::class.java) }
        entered.await(); val stopping = async { if (stopProvider) owner.stop() else reader.stop() }
        cleanup.await(); assertFalse(stopping.isCompleted); assertFalse(acquiring.isCompleted)
        finish.complete(Unit); assertTrue(runCatching { acquiring.await() }.exceptionOrNull() is CancellationException); stopping.await()
        owner.stop(); reader.stop()
    } }
    @Test fun `caller cancel cannot grant late service and cannot hide failed cleanup`() = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope(); val entered = CompletableDeferred<Unit>()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publishAsyncFactory(capability, IAsyncFactoryCounter::class.java) { context ->
            context.resources.defer { throw IOException("Synthetic cleanup failure") }; entered.complete(Unit); awaitCancellation()
        }
        val acquiring = async { registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(capability, IAsyncFactoryCounter::class.java) }
        entered.await(); acquiring.cancel(); val error = runCatching { acquiring.await() }.exceptionOrNull(); assertNotNull(error)
        assertTrue(error is CancellationException)
        // A cancelled Deferred may expose its JobCancellationException, not the factory's throwable.
        // The retained ownership result, not that exception object's shape, must preserve cleanup failure.
        val failedStop = runCatching { reader.stop() }.exceptionOrNull(); assertNotNull(failedStop)
        assertTrue(failedStop!!.stackTraceToString().contains("Synthetic cleanup failure"))
        assertEquals(ResourceScopeState.Failed, reader.state)
        assertTrue(runCatching { owner.stop() }.isFailure); assertEquals(ResourceScopeState.Failed, owner.state)
    } }
    @Test fun `revoked provider cannot grant late factory result`() = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope(); val id = PluginInstanceId.new()
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); var cleaned = false
        registry.bindPublisher(provider(), id, owner).publishAsyncFactory(capability, IAsyncFactoryCounter::class.java) { context ->
            context.resources.defer { cleaned = true }; entered.complete(Unit); finish.await(); implementation()
        }
        val acquiring = async { runCatching { registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(capability, IAsyncFactoryCounter::class.java) } }
        entered.await(); registry.revokeProvider(id); finish.complete(Unit)
        assertTrue(acquiring.await().exceptionOrNull() is ServiceAccessException); assertTrue(cleaned); assertEquals(0, reader.pendingCleanupCount)
        reader.stop(); owner.stop()
    } }
    @Test fun `async factory cannot bypass native management contract guard`() = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope()
        val publisher = registry.bindPublisher(provider(), PluginInstanceId.new(), owner)
        val error = runCatching { publisher.publishAsyncFactory(capability, IPluginImportCommands::class.java) { error("Must not execute") } }.exceptionOrNull()
        assertTrue(error is ServiceAccessException); assertEquals(PluginFailureCode.Unauthorized, (error as ServiceAccessException).code); owner.stop()
    } }
}
