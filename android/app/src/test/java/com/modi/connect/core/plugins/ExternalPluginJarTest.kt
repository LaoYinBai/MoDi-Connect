package com.modi.connect.core.plugins

import java.io.File
import java.net.URLClassLoader
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class ExternalPluginJarTest {
    @Test fun `external jar uses host SDK while private types remain outside host`() = runBlocking {
        val root = generateSequence(File(requireNotNull(System.getProperty("user.dir")))) { it.parentFile }
            .first { File(it, "version.json").isFile }
        val pluginJar = File(root, "android/plugin-fixtures/local-probe/build/libs/local-probe.jar")
        val privateJar = File(root, "android/plugin-fixtures/private-probe/build/libs/private-probe.jar")
        assertTrue("Independent plugin JAR must be built", pluginJar.isFile)
        assertTrue(privateJar.isFile)
        val parent = IPlugin::class.java.classLoader
        assertThrows(ClassNotFoundException::class.java) { Class.forName("com.modi.probe.local.LocalProbePlugin", false, parent) }
        URLClassLoader(arrayOf(pluginJar.toURI().toURL(), privateJar.toURI().toURL()), parent).use { loader ->
            val implementation = loader.loadClass("com.modi.probe.local.LocalProbePlugin")
            val plugin = implementation.getDeclaredConstructor().newInstance() as IPlugin
            assertSame(loader, implementation.classLoader)
            assertEquals("private-probe-v1", implementation.getMethod("getDependencyIdentity").invoke(plugin))
            plugin.initialize(TestContext())
            val first = (plugin as IBusinessPlugin).createInstance(
                TestBusinessContext(BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.Local, ExecutionGeneration.from(1))))
            first.start()
            assertEquals(BusinessInstanceState.Running, first.snapshot.state)
            plugin.release()
            assertEquals(BusinessInstanceState.Stopped, first.snapshot.state)
        }
        // URLClassLoader closure releases file handles, not a security sandbox or proof of GC.
    }

    private class TestContext : IPluginContext, IServiceResolver {
        override val pluginId = PluginId.parse("test.local")
        override val instanceId = PluginInstanceId.new()
        override val services: IServiceResolver = this
        override val resources: IResourceScope get() = throw UnsupportedOperationException("P02 loader fixture explicitly owns its test task")
        override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> =
            throw UnsupportedOperationException("No services required")
    }
    private class TestBusinessContext(override val request: BusinessInstanceRequest) : IBusinessContext {
        override val resources: IResourceScope get() = throw UnsupportedOperationException("P02 fixture explicitly owns its test task")
        override val services: IServiceResolver get() = throw UnsupportedOperationException("No business services requested")
    }
}
