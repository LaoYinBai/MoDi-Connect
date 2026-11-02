package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.peers.*
import com.modi.connect.sessions.TransportRuntime
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class PeerDiscoveryTest {
    @Test fun `slow provider does not block passive sibling and no source grants trust`() = runBlocking { withTimeout(5000) {
        val directory = PeerDirectory(); val slow = TransportProviderId.parse("community.slow"); val fast = TransportProviderId.parse("community.fast"); var active = true
        val plugin = PeerDiscoveryPlugin(directory, { if (active) listOf(TransportProviderDescriptor(slow, TransportDeliveryMode.Message, 1024), TransportProviderDescriptor(fast, TransportDeliveryMode.Message, 1024)) else emptyList() },
            { id -> if (id == slow) awaitCancellation(); listOf(TransportObservation(TransportEndpoint.parse("opaque:remote"), "untrusted candidate")) }, 10)
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(directory) }),
            HostPluginDefinition(TransportRuntime.declaration, { object : IPlugin { override suspend fun initialize(context: IPluginContext) { }; override suspend fun release() { } } }),
            HostPluginDefinition(PeerDiscoveryPlugin.declaration, { plugin })))
        host.initialize(); while (directory.getSnapshot().observations.isEmpty()) delay(1)
        assertEquals(fast, directory.getSnapshot().observations.single().provider); assertTrue(directory.getSnapshot().peers.isEmpty()); assertTrue(directory.getSnapshot().targets.isEmpty())
        active = false; while (directory.getSnapshot().observations.isNotEmpty()) delay(1); host.shutdown()
    } }    @Test fun `registration rejected during invalidation closes own source without cleanup failure`() = runBlocking { withTimeout(5000) {
        val directory = PeerDirectory(); val resources = StoppingResources(); val id = TransportProviderId.parse("community.test")
        val plugin = PeerDiscoveryPlugin(directory, { listOf(TransportProviderDescriptor(id, TransportDeliveryMode.Message, 1024)) }, { error("Must not discover") })
        plugin.initialize(object : IPluginContext {
            override val pluginId = PeerDiscoveryPlugin.declaration.id; override val instanceId = PluginInstanceId.new()
            override val services: IServiceResolver get() = error("No service lookup expected"); override val resources: IResourceScope = resources
        })
        resources.work!!.awaitCompletion(); assertTrue(directory.getSnapshot().observations.isEmpty()); plugin.release(); resources.parent.stop()
    } }
    private class StoppingResources : IChildResourceScopeFactory {
        val parent = OwnedResourceScope(); var work: IOwnedWork? = null
        override fun launch(backgroundWork: suspend () -> Unit): IOwnedWork = parent.launch(backgroundWork).also { work = it }
        override fun defer(cleanup: suspend () -> Unit) = parent.defer(cleanup)
        override fun createChild(): IChildResourceScope = throw ResourceScopeStoppedException()
    }

}
