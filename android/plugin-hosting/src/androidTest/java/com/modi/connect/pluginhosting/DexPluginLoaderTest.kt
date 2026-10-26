package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.security.MessageDigest

@RunWith(AndroidJUnit4::class)
class DexPluginLoaderTest {
    @Test fun externalDexUsesHostSdkAndIndependentPrivateDependency() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val bytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        assertThrows(ClassNotFoundException::class.java) {
            Class.forName("com.modi.probe.local.LocalProbePlugin", false, IPlugin::class.java.classLoader)
        }
        val inspected = DexPluginLoader.inspect(instrumentation.targetContext, PluginId.parse("test.metadata"), "0.0.1-alpha.1+source.7",
            bytes, sha(bytes), "com.modi.probe.local.LocalProbePlugin")
        assertFalse(inspected.canWrite())
        assertThrows(ClassNotFoundException::class.java) {
            Class.forName("com.modi.probe.local.LocalProbePlugin", false, IPlugin::class.java.classLoader)
        }
        val loaded = DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.local"), "0.0.1",
            bytes, sha(bytes), "com.modi.probe.local.LocalProbePlugin")
        val plugin = loaded.plugin
        assertTrue(plugin is IBusinessPlugin)
        assertNotSame(IPlugin::class.java.classLoader, plugin.javaClass.classLoader)
        assertEquals("private-probe-v1", plugin.javaClass.getMethod("getDependencyIdentity").invoke(plugin))
        assertFalse(loaded.inventoryFile.canWrite())
        plugin.initialize(TestContext())
        val instance = (plugin as IBusinessPlugin).createInstance(
            TestBusinessContext(BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.Local, ExecutionGeneration.from(1))))
        instance.start()
        assertEquals(BusinessInstanceState.Running, instance.snapshot.state)
        loaded.release()
        assertEquals(BusinessInstanceState.Stopped, instance.snapshot.state)
        assertThrows(IllegalStateException::class.java) { loaded.plugin }
        loaded.release()
        val reloaded = DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.local"), "0.0.1",
            bytes, sha(bytes), "com.modi.probe.local.LocalProbePlugin")
        assertNotSame(plugin.javaClass.classLoader, reloaded.plugin.javaClass.classLoader)
        reloaded.plugin.initialize(TestContext())
        reloaded.release()
    }

    @Test fun hashMismatchAndDuplicateSdkAreRejectedBeforePluginConstruction() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val bytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        assertThrows(IllegalArgumentException::class.java) {
            DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.bad-hash"), "0.0.1",
                bytes, "0".repeat(64), "com.modi.probe.local.LocalProbePlugin")
        }
        val duplicate = instrumentation.context.assets.open("probe/duplicate-sdk.jar").use { it.readBytes() }
        assertThrows(IllegalArgumentException::class.java) {
            DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.duplicate"), "0.0.1",
                duplicate, sha(duplicate), "com.modi.probe.local.LocalProbePlugin")
        }
    }

    @Test fun stopFailureDoesNotReportLogicalUnload() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val bytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        val loaded = DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.stop-fail"), "0.0.1",
            bytes, sha(bytes), "com.modi.probe.local.LocalProbePlugin")
        val plugin = loaded.plugin
        plugin.initialize(TestContext())
        val flag = plugin.javaClass.getMethod("setFailRelease", Boolean::class.javaPrimitiveType)
        flag.invoke(plugin, true)
        try {
            try { loaded.release(); fail("Expected stop failure") } catch (_: IllegalStateException) { }
            assertSame(plugin, loaded.plugin)
        } finally {
            flag.invoke(plugin, false)
            plugin.release()
        }
    }

    private fun sha(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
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
