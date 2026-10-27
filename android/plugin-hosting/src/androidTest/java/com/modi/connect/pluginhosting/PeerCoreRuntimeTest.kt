package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.peers.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

/** Actual ART/SDK/service-host consumer. No networking, pair/connect calls, UI or product data access. */
@RunWith(AndroidJUnit4::class)
class PeerCoreRuntimeTest {
    @Test fun corePeerPluginAndScopedConsumerRunOnARTWithoutUI() = runBlocking<Unit> {
        val directory = PeerDirectory(); val core = PeerDirectoryPlugin(directory)
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(PeerDirectoryPlugin.declaration, { core })))
        val updated = CompletableDeferred<Unit>(); val client = Client(updated)
        val declaration = PluginManifest(PluginId.parse("test.peer-client"), "test.publisher", "0.1.0", "^0.1.3",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf("peer.directory", "peer.updates", "peer.targets")
                .map { ServiceDependency(CapabilityId.parse(it), "^0.1.0") })
        try {
            host.initialize(); host.registerExternal(HostPluginDefinition(declaration, { client })); host.activateExternal(declaration.id)
            val source = directory.openSource(TransportProviderId.parse("test.offline"))
            source.observe("one", 1, TransportEndpoint.parse("opaque:local-test-only"), "ART candidate")
            withTimeout(5000) { updated.await() }
            val observation = client.query.service.getSnapshot().observations.single()
            val confirmation = client.commands.service.confirmTarget(observation.id)
            assertEquals(confirmation, client.query.service.getSnapshot().targets.single().confirmationId)
            assertTrue(directory.getSnapshot().peers.isEmpty())
            val cached = client.updates.service
            host.deactivateExternal(declaration.id)
            assertThrows(ServiceAccessException::class.java) { cached.getStatus() }
            assertTrue(directory.getSnapshot().targets.isEmpty()); assertEquals(1, directory.getSnapshot().observations.size)
            assertTrue(host.coreBootstrapSucceeded)
            host.shutdown()
            assertThrows(IllegalStateException::class.java) { source.observe("late", 2, TransportEndpoint.parse("opaque:late"), "Late") }
        } finally { host.shutdown() }
    }
    private class Client(private val updated: CompletableDeferred<Unit>) : IPlugin {
        lateinit var query: IServiceLease<IPeerDirectory>
        lateinit var commands: IServiceLease<IPeerTargetCommands>
        lateinit var updates: IServiceLease<IPeerUpdates>
        override suspend fun initialize(context: IPluginContext) {
            query = context.services.acquire(CapabilityId.parse("peer.directory"), IPeerDirectory::class.java)
            commands = context.services.acquire(CapabilityId.parse("peer.targets"), IPeerTargetCommands::class.java)
            updates = context.services.acquire(CapabilityId.parse("peer.updates"), IPeerUpdates::class.java)
            updates.service.subscribe { snapshot -> if (snapshot.observations.any { it.advertisedName == "ART candidate" }) updated.complete(Unit) }
        }
        override suspend fun release() { updates.release(); commands.release(); query.release() }
    }
}
