package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class ScopedServiceRegistryTest {
    @Test fun `binding resources follow one lease and provider shutdown cleans remaining bindings`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val cleanups = AtomicInteger()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { context ->
            (context as IServiceBindingContext).resources.defer { cleanups.incrementAndGet(); Unit }; implementation()
        }
        val one = registry.bindConsumer(consumer(), PluginInstanceId.new(), a).acquire(counter, ICounter::class.java)
        val two = registry.bindConsumer(consumer(), PluginInstanceId.new(), b).acquire(counter, ICounter::class.java)
        one.release(); assertEquals(1, cleanups.get()); assertEquals(42, two.service.read())
        owner.stop(); assertEquals(2, cleanups.get())
        assertThrows(ServiceAccessException::class.java) { two.service.read() }; a.stop(); b.stop()
    }
    @Test fun `in flight service call drains before binding cleanup`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val entered = CountDownLatch(1); val resume = CountDownLatch(1); var cleaned = false
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { context ->
            (context as IServiceBindingContext).resources.defer { cleaned = true }
            object : ICounter { override fun read(): Int { entered.countDown(); check(resume.await(5, TimeUnit.SECONDS)); return 42 } }
        }
        val lease = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java)
        val cached = lease.service; val call = async(Dispatchers.Default) { cached.read() }
        assertTrue(entered.await(5, TimeUnit.SECONDS))
        val release = async(start = CoroutineStart.UNDISPATCHED) { lease.release() }
        try { assertFalse(release.isCompleted); assertFalse(cleaned) } finally { resume.countDown() }
        assertEquals(42, call.await()); release.await(); assertTrue(cleaned); reader.stop(); owner.stop()
    }
    @Test fun `released bindings free owner cleanup budget`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope(4)
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { implementation() }
        val resolver = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader)
        repeat(12) { resolver.acquire(counter, ICounter::class.java).release() }
        assertEquals(0, reader.pendingCleanupCount); reader.stop(); owner.stop()
    }
    @Test fun `child work failure belongs to consumer not provider`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope(); lateinit var work: IOwnedWork
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { context ->
            work = (context as IServiceBindingContext).resources.launch { throw IOException("subscriber failed") }; implementation()
        }
        val lease = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java)
        assertTrue(runCatching { work.awaitCompletion() }.exceptionOrNull() is IOException)
        lease.release(); assertEquals(1, reader.workFailures.size); assertTrue(owner.workFailures.isEmpty()); reader.stop(); owner.stop()
    }
    @Test fun `parent stop cancels child before joining dependent parent work`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope(); lateinit var work: IOwnedWork
        val entered = CompletableDeferred<Unit>()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { context ->
            work = (context as IServiceBindingContext).resources.launch { entered.complete(Unit); awaitCancellation() }; implementation()
        }
        val lease = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java)
        entered.await(); reader.launch { withContext(NonCancellable) { runCatching { work.awaitCompletion() }; Unit } }
        try { withTimeout(5000) { reader.stop() } } finally { lease.release(); owner.stop() }
        assertEquals(ResourceScopeState.Stopped, reader.state)
    }
    @Test fun `factory and cleanup errors stay observable and quarantined`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val registration = registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { context ->
            (context as IServiceBindingContext).resources.defer { throw IOException("cleanup refused") }
            throw IllegalStateException("factory refused")
        }
        val failure = runCatching { registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java) }.exceptionOrNull()
        assertEquals("factory refused", failure?.message)
        assertTrue(failure!!.suppressed.any { it is OwnedCleanupException })
        assertTrue(runCatching { registration.release() }.isFailure)
        assertTrue(runCatching { reader.stop() }.isFailure); assertTrue(runCatching { owner.stop() }.isFailure)
    }
    @Test fun `factory resource contexts cannot be published as ordinary services`() {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope()
        assertThrows(ServiceAccessException::class.java) {
            registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, IServiceBindingContext::class.java) { error("Must not construct") }
        }
    }
    @Test fun `real service lease uses semantic range solver`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { implementation() }
        val lease = registry.bindConsumer(consumer(">=0.1.0 <1.0.0"), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java)
        assertEquals(42, lease.service.read()); reader.stop(); owner.stop()
    }
    interface ICounter { fun read(): Int }
    interface IClosableCounter : ICounter, AutoCloseable
    interface ISuspendCounter { suspend fun read(): Int }
    interface IAsyncCounter { fun read(): Deferred<Int> }
    private val counter = CapabilityId.parse("test.counter")
    private fun provider(id: String = "test.provider", roles: List<PluginRole> = listOf(PluginRole.CoreService)) = PluginManifest(
        PluginId.parse(id), "test.publisher", "0.1.0", "*", roles = roles,
        providedServices = listOf(ProvidedService(counter, "0.1.0")))
    private fun consumer(range: String = "*") = PluginManifest(PluginId.parse("test.consumer"),
        "test.publisher", "0.1.0", "*", roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(counter, range)))
    private fun implementation() = object : ICounter { override fun read() = 42 }
    private suspend fun failure(code: PluginFailureCode, body: suspend () -> Unit) {
        val error = runCatching { body() }.exceptionOrNull()
        assertEquals("Actual failure: $error", code, (error as? ServiceAccessException)?.code)
    }

    @Test fun `consumer release revokes cached facade without closing other consumer`() = runBlocking {
        val registry = ScopedServiceRegistry()
        val owner = OwnedResourceScope()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { implementation() }
        val first = OwnedResourceScope(); val second = OwnedResourceScope()
        val a = registry.bindConsumer(consumer(), PluginInstanceId.new(), first).acquire(counter, ICounter::class.java)
        val b = registry.bindConsumer(consumer(), PluginInstanceId.new(), second).acquire(counter, ICounter::class.java)
        val cached = a.service
        assertEquals(42, cached.read())
        first.stop()
        failure(PluginFailureCode.Unavailable) { cached.read() }
        assertEquals(42, b.service.read())
        second.stop(); owner.stop()
    }

    @Test fun `undeclared dependency does not invoke provider factory`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        var invoked = false
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) {
            invoked = true; implementation()
        }
        val undeclared = PluginManifest(PluginId.parse("test.undeclared"), "test.publisher", "0.1.0", "*", roles = listOf(PluginRole.Business))
        failure(PluginFailureCode.Unauthorized) { registry.bindConsumer(undeclared, PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java) }
        assertFalse(invoked)
        reader.stop(); owner.stop()
    }

    @Test fun `role claim cannot publish protected capability`() = runBlocking {
        val registry = ScopedServiceRegistry(mapOf(counter to PluginId.parse("core.counter")))
        val scope = OwnedResourceScope()
        failure(PluginFailureCode.Unauthorized) {
            registry.bindPublisher(provider("community.rogue", listOf(PluginRole.CoreService)), PluginInstanceId.new(), scope)
                .publish(counter, ICounter::class.java) { implementation() }
        }
        scope.stop()
    }

    @Test fun `healthy lease prevents unregister while explicit revoke invalidates cached facade`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val id = PluginInstanceId.new()
        val registration = registry.bindPublisher(provider(), id, owner).publish(counter, ICounter::class.java) { implementation() }
        val lease = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java)
        val cached = lease.service
        assertTrue(runCatching { registration.release() }.exceptionOrNull() is IllegalStateException)
        assertEquals(42, cached.read())
        registry.revokeProvider(id)
        failure(PluginFailureCode.Unavailable) { cached.read() }
        registration.release(); reader.stop(); owner.stop()
    }

    @Test fun `version and contract mismatches fail explicitly`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        registry.bindPublisher(provider(), PluginInstanceId.new(), owner).publish(counter, ICounter::class.java) { implementation() }
        failure(PluginFailureCode.Incompatible) { registry.bindConsumer(consumer("9.0.0"), PluginInstanceId.new(), reader).acquire(counter, ICounter::class.java) }
        failure(PluginFailureCode.Incompatible) { registry.bindConsumer(consumer(), PluginInstanceId.new(), reader).acquire(counter, Runnable::class.java) }
        reader.stop(); owner.stop()
    }

    @Test fun `disposal suspend and asynchronous control contracts are rejected`() = runBlocking {
        val registry = ScopedServiceRegistry(); val scope = OwnedResourceScope()
        val publisher = registry.bindPublisher(provider(), PluginInstanceId.new(), scope)
        failure(PluginFailureCode.Incompatible) { publisher.publish(counter, IClosableCounter::class.java) { error("unused") } }
        failure(PluginFailureCode.Incompatible) { publisher.publish(counter, ISuspendCounter::class.java) { error("unused") } }
        failure(PluginFailureCode.Incompatible) { publisher.publish(counter, IAsyncCounter::class.java) { error("unused") } }
        scope.stop()
    }

    @Test fun `factory failure releases usage and propagates original exception`() = runBlocking {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val registration = registry.bindPublisher(provider(), PluginInstanceId.new(), owner)
            .publish(counter, ICounter::class.java) { throw IllegalArgumentException("fixture failure") }
        val resolver = registry.bindConsumer(consumer(), PluginInstanceId.new(), reader)
        assertTrue(runCatching { resolver.acquire(counter, ICounter::class.java) }.exceptionOrNull() is IllegalArgumentException)
        registration.release(); reader.stop(); owner.stop()
    }
}
