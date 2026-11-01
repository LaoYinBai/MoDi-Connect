package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class NativeAttachmentTest {
    private class Probe : IPlugin {
        var initialized = false
        override suspend fun initialize(context: IPluginContext) { initialized = true }
        override suspend fun release() { }
    }
    private fun manifest(id: String) = PluginManifest(PluginId.parse(id), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService))
    @Test fun `trusted attachment receives initialized instance and scoped identity before publication`() = runBlocking { withTimeout(5000) {
        val manifest = manifest("test.native-hook"); val probe = Probe(); var detached = 0; var owner = PluginInstanceId.new(); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { implementation, context ->
            assertSame(probe, implementation); assertTrue(probe.initialized); assertEquals(manifest.id, context.pluginId); owner = context.instanceId
            assertFalse(host.isCurrentPlugin(owner)); withContext(Dispatchers.Default) { host.snapshots }
            context.resources.defer { detached++; Unit }
        }))
        host.initialize(); host.activateExternal(manifest.id); assertTrue(host.isCurrentPlugin(owner))
        host.deactivateExternal(manifest.id); assertFalse(host.isCurrentPlugin(owner)); assertEquals(1, detached)
        val previous = owner; host.activateExternal(manifest.id); assertFalse(host.isCurrentPlugin(previous)); assertTrue(host.isCurrentPlugin(owner))
        host.shutdown(); assertFalse(host.isCurrentPlugin(owner)); assertEquals(2, detached)
    } }
    @Test fun `failed native attachment cleans registration and is never active`() = runBlocking { withTimeout(5000) {
        val manifest = manifest("test.native-failure"); var detached = 0; var owner = PluginInstanceId.new(); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(manifest, { Probe() }, attachNative = { _, context ->
            owner = context.instanceId; context.resources.defer { detached++; Unit }; throw IOException("Synthetic native attachment failure")
        }))
        host.initialize(); assertTrue(runCatching { host.activateExternal(manifest.id) }.exceptionOrNull() is IOException)
        assertFalse(host.isCurrentPlugin(owner)); assertEquals(1, detached); host.shutdown()
    } }
}
