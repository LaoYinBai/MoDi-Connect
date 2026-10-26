package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.PluginId
import java.io.File
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PrivateDependencyVersionsTest {
    @Test fun samePrivateLibraryNameHasIndependentImplementationsInTwoInventories() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val arguments = InstrumentationRegistry.getArguments()
        val path = arguments.getString("alternateDexPath")
        assumeTrue("Supply the explicitly built private-v2 fixture", path != null)
        val firstBytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        val secondBytes = File(checkNotNull(path)).readBytes()
        val expectedHash = checkNotNull(arguments.getString("alternateDexSha"))
        assertEquals(expectedHash.lowercase(), VerifiedPluginPackage.digest(secondBytes).lowercase())
        val entry = "com.modi.probe.local.LocalProbePlugin"
        val first = DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.private-one"), "0.1.0",
            firstBytes, VerifiedPluginPackage.digest(firstBytes), entry)
        val second = DexPluginLoader.load(instrumentation.targetContext, PluginId.parse("test.private-two"), "0.1.0",
            secondBytes, expectedHash, entry)
        try {
            fun value(load: LoadedDexPlugin) = load.plugin.javaClass.getMethod("getDependencyIdentity").invoke(load.plugin)
            assertEquals("private-probe-v1", value(first)); assertEquals("private-probe-v2", value(second))
            assertNotSame(first.plugin.javaClass.classLoader, second.plugin.javaClass.classLoader)
        } finally { first.release(); second.release() }
    }
}
