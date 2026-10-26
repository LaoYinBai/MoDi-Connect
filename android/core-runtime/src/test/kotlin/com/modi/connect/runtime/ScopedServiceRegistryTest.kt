package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class ScopedServiceRegistryTest {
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
