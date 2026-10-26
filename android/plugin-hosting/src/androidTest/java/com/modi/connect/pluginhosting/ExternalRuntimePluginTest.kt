package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger

@RunWith(AndroidJUnit4::class)
class ExternalRuntimePluginTest {
    @Test fun actualExternalDexUsesRuntimeServicesAndIndependentBusinessOwners() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val bytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        val entry = "com.modi.probe.local.OwnedLocalProbePlugin"
        assertThrows(ClassNotFoundException::class.java) { Class.forName(entry, false, IPlugin::class.java.classLoader) }
        val external = PluginManifest(PluginId.parse("test.runtime-local"), "test.publisher", "0.0.1", "*",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("test.events"), "*")))
        val sha = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
        val loaded = DexPluginLoader.load(instrumentation.targetContext, external.id, external.version, bytes, sha, entry)
        val plugin = loaded.plugin
        val count = AtomicInteger()
        val capability = CapabilityId.parse("test.events")
        val core = PluginManifest(PluginId.parse("core.events"), "test.publisher", "0.0.1", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { object : IPlugin, IServicePlugin {
            override suspend fun initialize(context: IPluginContext) { }
            override suspend fun release() { }
            override fun registerServices(publisher: IServicePublisher) {
                publisher.publish(capability, Runnable::class.java) { Runnable { count.incrementAndGet() } }
            }
        } })))
        try {
            host.registerExternal(HostPluginDefinition(external, { loaded.plugin }, loaded::releaseImplementation, loaded::release))
            host.initialize(); host.activateExternal(external.id)
            assertEquals(1, count.get())
            assertNotSame(IPlugin::class.java.classLoader, plugin.javaClass.classLoader)
            assertEquals("private-probe-v1", plugin.javaClass.getMethod("getDependencyIdentity").invoke(plugin))
            val first = host.createBusiness(external.id, BusinessScope.Local)
            val second = host.createBusiness(external.id, BusinessScope.Local)
            first.start(); second.start(); first.stop()
            assertEquals(BusinessInstanceState.Running, second.snapshot.state)
            assertEquals(1, plugin.javaClass.getMethod("getCleanupCount").invoke(plugin))
            host.deactivateExternal(external.id)
            assertEquals(BusinessInstanceState.Stopped, second.snapshot.state)
            assertEquals(2, plugin.javaClass.getMethod("getCleanupCount").invoke(plugin))
            assertThrows(IllegalStateException::class.java) { loaded.plugin }
            assertTrue(runCatching { first.start() }.isFailure)
        } finally { host.shutdown() }
    }
}
