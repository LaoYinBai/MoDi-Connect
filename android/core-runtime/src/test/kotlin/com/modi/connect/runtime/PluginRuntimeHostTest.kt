package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class PluginRuntimeHostTest {
    @Test fun `startup selections follow dependencies and state flow observes release`() = runBlocking {
        val order = mutableListOf<String>(); val host = PluginRuntimeHost(emptyList())
        val provider = manifest("community.z-provider")
        val consumer = manifest("community.a-consumer", packages = listOf(PackageDependency(provider.id, "*")))
        val transport = manifest("community.transport", roles = listOf(PluginRole.Transport), packages = listOf(PackageDependency(consumer.id, "*")))
        host.registerExternal(HostPluginDefinition(consumer, { order.add("consumer"); Probe() }), true)
        host.registerExternal(HostPluginDefinition(transport, { order.add("transport"); TransportProbe() }), true)
        host.registerExternal(HostPluginDefinition(provider, { order.add("provider"); Probe() }), true)
        host.initialize()
        assertEquals(listOf("provider", "consumer", "transport"), order)
        assertTrue(host.snapshots.all { !it.protectedCore && it.state == PluginRuntimeState.Initialized })
        host.shutdown()
        val stopped = withTimeout(3000) { host.snapshotChanges.first { it.size == 3 && it.all { entry -> entry.state == PluginRuntimeState.Released } } }
        assertEquals(3, stopped.size)
    }
    @Test fun `incompatible core dependency fails before any factory runs`() = runBlocking {
        val provider = manifest("core.provider"); var calls = 0
        val consumer = manifest("core.consumer", packages = listOf(PackageDependency(provider.id, ">=9.0.0")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(provider, { calls++; Probe() }), HostPluginDefinition(consumer, { calls++; Probe() })))
        assertTrue(runCatching { host.initialize() }.exceptionOrNull() is ServiceAccessException)
        assertEquals(0, calls); assertFalse(host.coreBootstrapSucceeded); host.shutdown()
    }
    @Test fun `throwing constructor cannot authorize release or retry`() = runBlocking {
        val plugin = manifest("community.constructor")
        var calls = 0
        val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(plugin, { calls++; throw IOException("effects unknown") }))
        host.initialize()
        assertTrue(runCatching { host.activateExternal(plugin.id) }.isFailure)
        assertEquals(PluginRuntimeState.ReleaseFailed, host.snapshots.single().state)
        assertTrue(runCatching { host.deactivateExternal(plugin.id) }.isFailure)
        assertTrue(runCatching { host.activateExternal(plugin.id) }.isFailure)
        assertEquals(1, calls)
        assertTrue(runCatching { host.shutdown() }.isFailure)
    }
    interface ICounter { fun read(): Int }
    private val counter = CapabilityId.parse("test.counter")
    private fun manifest(id: String, roles: List<PluginRole> = listOf(PluginRole.CoreService),
        exports: List<ProvidedService> = emptyList(), services: List<ServiceDependency> = emptyList(),
        packages: List<PackageDependency> = emptyList()) = PluginManifest(PluginId.parse(id), "test.publisher", "0.1.0", "*",
        roles = roles, providedServices = exports, serviceDependencies = services, packageDependencies = packages)

    @Test fun `zero business and zero UI bootstrap succeeds and concurrent shutdown cleans once`() = runBlocking {
        val plugin = Probe(); val core = manifest("core.diagnostics")
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { plugin })))
        coroutineScope { listOf(async { host.initialize() }, async { host.initialize() }).awaitAll() }
        assertTrue(host.coreBootstrapSucceeded)
        assertTrue(host.snapshots.single().protectedCore)
        assertEquals(1, plugin.initializeCalls)
        coroutineScope { listOf(async { host.shutdown() }, async { host.shutdown() }).awaitAll() }
        assertEquals(1, plugin.cleanupCount)
        assertEquals(1, plugin.releaseCalls)
    }

    @Test fun `external role cannot promote or replace protected identity`() = runBlocking {
        val core = manifest("core.identity"); val external = manifest("community.claim")
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { Probe() })))
        assertTrue(runCatching { host.registerExternal(HostPluginDefinition(core, { Probe() })) }.isFailure)
        host.registerExternal(HostPluginDefinition(external, { Probe() }))
        host.initialize(); host.activateExternal(external.id)
        assertFalse(host.snapshots.single { it.id == external.id }.protectedCore)
        assertTrue(runCatching { host.deactivateExternal(core.id) }.isFailure)
        host.deactivateExternal(external.id); host.shutdown()
    }

    @Test fun `optional initialization failure does not erase core`() = runBlocking {
        val core = manifest("core.identity"); val bad = manifest("community.broken")
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { Probe() })))
        host.registerExternal(HostPluginDefinition(bad, { Probe(failInitialize = true) }))
        host.initialize()
        assertTrue(runCatching { host.activateExternal(bad.id) }.exceptionOrNull() is IOException)
        assertTrue(host.coreBootstrapSucceeded)
        assertEquals(PluginRuntimeState.InitializeFailed, host.snapshots.single { it.id == bad.id }.state)
        host.shutdown()
    }

    @Test fun `required dependency fails before executing factory`() = runBlocking {
        var called = false
        val core = manifest("core.consumer", packages = listOf(PackageDependency(PluginId.parse("missing.core"), "*")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { called = true; Probe() })))
        assertTrue(runCatching { host.initialize() }.exceptionOrNull() is PluginGraphException)
        assertFalse(called); assertFalse(host.coreBootstrapSucceeded)
        host.shutdown()
    }

    @Test fun `declared service must actually be published before dependent initializes`() = runBlocking {
        val provider = manifest("core.provider", exports = listOf(ProvidedService(counter, "0.1.0")))
        val consumer = manifest("core.consumer", services = listOf(ServiceDependency(counter, "*")))
        var read = 0
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(consumer, { object : Probe() {
            override suspend fun initialize(context: IPluginContext) {
                super.initialize(context)
                read = context.services.acquire(counter, ICounter::class.java).service.read()
            }
        } }), HostPluginDefinition(provider, { object : Probe(), IServicePlugin {
            override fun registerServices(publisher: IServicePublisher) {
                publisher.publish(counter, ICounter::class.java) { object : ICounter { override fun read() = 42 } }
            }
        } })))
        host.initialize(); assertEquals(42, read); host.shutdown()
        val missing = PluginRuntimeHost(listOf(HostPluginDefinition(provider, { Probe() })))
        assertTrue(runCatching { missing.initialize() }.isFailure)
        assertFalse(missing.coreBootstrapSucceeded)
        missing.shutdown()
    }

    @Test fun `transport installation and removal require restart`() = runBlocking {
        val host = PluginRuntimeHost(emptyList()); val transport = manifest("community.wan", listOf(PluginRole.Transport))
        host.registerExternal(HostPluginDefinition(transport, { TransportProbe() }))
        host.initialize()
        assertEquals(PluginRuntimeState.Initialized, host.snapshots.single().state)
        assertTrue(runCatching { host.deactivateExternal(transport.id) }.isFailure)
        val later = manifest("community.zigbee", listOf(PluginRole.Transport))
        host.registerExternal(HostPluginDefinition(later, { TransportProbe() }))
        assertEquals(PluginRuntimeState.PendingRestart, host.snapshots.single { it.id == later.id }.state)
        assertTrue(runCatching { host.activateExternal(later.id) }.isFailure)
        host.shutdown()
    }

    @Test fun `owned core failure invalidates bootstrap without claiming successful cleanup`() = runBlocking {
        val fail = CompletableDeferred<Unit>()
        val core = manifest("core.worker")
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { object : Probe() {
            override suspend fun initialize(context: IPluginContext) {
                super.initialize(context)
                context.resources.launch { fail.await(); throw IOException("injected worker failure") }
            }
        } })))
        host.initialize(); assertTrue(host.coreBootstrapSucceeded)
        fail.complete(Unit)
        withTimeout(3000) { while (host.coreBootstrapSucceeded) delay(1) }
        host.shutdown()
        assertNotNull(host.snapshots.single().failure)
    }

    @Test fun `failed release retains code and forbids replacement`() = runBlocking {
        val host = PluginRuntimeHost(emptyList()); val optional = manifest("community.stuck")
        var codeReleased = false
        host.registerExternal(HostPluginDefinition(optional, { Probe(failRelease = true) }, releaseCode = { codeReleased = true }))
        host.initialize(); host.activateExternal(optional.id)
        assertTrue(runCatching { host.deactivateExternal(optional.id) }.isFailure)
        assertFalse(codeReleased)
        assertEquals(PluginRuntimeState.ReleaseFailed, host.snapshots.single().state)
        assertTrue(runCatching { host.activateExternal(optional.id) }.isFailure)
        assertTrue(runCatching { host.shutdown() }.isFailure)
    }

    @Test fun `retained business controller cannot restart after plugin code release`() = runBlocking {
        val host = PluginRuntimeHost(emptyList()); val local = manifest("community.local", listOf(PluginRole.Business))
        var created = 0
        host.registerExternal(HostPluginDefinition(local, { object : Probe(), IBusinessPlugin {
            override fun createInstance(context: IBusinessContext): IBusinessInstance {
                created++
                return object : IBusinessInstance {
                    override val snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope,
                        context.request.generation, BusinessInstanceState.Created)
                    override suspend fun start() { }
                    override suspend fun stop() { }
                }
            }
        } }))
        host.initialize(); host.activateExternal(local.id)
        val old = host.createBusiness(local.id, BusinessScope.Local)
        old.start(); host.deactivateExternal(local.id)
        assertTrue(runCatching { old.start() }.isFailure)
        assertEquals(1, created)
        host.activateExternal(local.id)
        assertTrue(runCatching { old.start() }.isFailure)
        assertEquals(1, created)
        val fresh = host.createBusiness(local.id, BusinessScope.Local)
        fresh.start(); assertEquals(2, created)
        host.shutdown()
    }

    private open class Probe(val failInitialize: Boolean = false, val failRelease: Boolean = false) : IPlugin {
        var initializeCalls = 0; var cleanupCount = 0; var releaseCalls = 0
        override suspend fun initialize(context: IPluginContext) {
            initializeCalls++
            context.resources.defer { cleanupCount++ }
            if (failInitialize) throw IOException("injected initialization failure")
        }
        override suspend fun release() { releaseCalls++; if (failRelease) throw IOException("injected release failure") }
    }
    private class TransportProbe : Probe(), ITransport {
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.provider"), TransportDeliveryMode.Message, 1024)
    }
}
