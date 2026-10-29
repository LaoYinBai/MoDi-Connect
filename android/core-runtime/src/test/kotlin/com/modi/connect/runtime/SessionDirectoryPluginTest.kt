package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class SessionDirectoryPluginTest {
    @Test fun `activity updates scoped by caller and callbacks do not hold registry lock`(): Unit = runBlocking {
        val registry = SessionRegistry(PeerId.parse("local")); val caller = PluginInstanceId.new(); val scope = OwnedResourceScope()
        val view = registry.createUpdatesView(caller, scope); val entered = CompletableDeferred<Unit>(); val resume = CountDownLatch(1)
        val latest = CompletableDeferred<SessionDirectorySnapshot>(); var calls = 0
        view.subscribe(object : ISessionSnapshotObserver {
            override fun onSnapshot(snapshot: SessionDirectorySnapshot) {
                calls++; if (calls == 1) { entered.complete(Unit); check(resume.await(5, TimeUnit.SECONDS)) }
                else if (snapshot.sessions.isNotEmpty()) latest.complete(snapshot)
            }
        })
        withTimeout(5000) { entered.await() }
        try {
            registry.open(PeerId.parse("private"), PluginInstanceId.new())
            registry.open(PeerId.parse("remote"), caller).bindConnection(PeerId.parse("remote"), ConnectionId.new(), TransportProviderId.parse("transport.lan"))
        } finally { resume.countDown() }
        val result = withTimeout(5000) { latest.await() }; assertEquals("remote", result.sessions.single().remotePeer.value)
        assertEquals(PeerSessionPhase.TransportBound, result.sessions.single().phase)
        scope.stop(); assertEquals(SessionSubscriptionState.Stopped, view.getStatus().state)
    }
    @Test fun `session core bootstraps without UI and reader stop cannot close sessions`(): Unit = runBlocking {
        val registry = SessionRegistry(PeerId.parse("local")); val plugin = SessionDirectoryPlugin(registry, ConnectionLeasePool(registry)); val reader = Reader()
        val manifest = PluginManifest(PluginId.parse("community.activity"), "test.publisher", "0.1.0", "*", roles = listOf(PluginRole.CoreService),
            serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("session.directory"), "^0.1.0")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { plugin })))
        host.registerExternal(HostPluginDefinition(manifest, { reader })); host.initialize(); host.activateExternal(manifest.id)
        assertTrue(host.coreBootstrapSucceeded); assertTrue(reader.directory.getSnapshot().sessions.isEmpty())
        val mine = registry.open(PeerId.parse("remote"), reader.id); registry.open(PeerId.parse("other"), PluginInstanceId.new())
        assertEquals(mine.getSnapshot().id, reader.directory.getSnapshot().sessions.single().id)
        host.deactivateExternal(manifest.id); assertTrue(runCatching { reader.directory.getSnapshot() }.exceptionOrNull() is ServiceAccessException)
        assertEquals(2, registry.getSnapshot().sessions.size); host.shutdown(); assertTrue(registry.getSnapshot().sessions.isEmpty())
        assertThrows(IllegalStateException::class.java) { registry.open(PeerId.parse("late"), PluginInstanceId.new()) }
    }
    @Test fun `shutdown retains unreleased business and never reports clean close`(): Unit = runBlocking {
        val registry = SessionRegistry(PeerId.parse("local")); val plugin = SessionDirectoryPlugin(registry, ConnectionLeasePool(registry))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { plugin }))); host.initialize()
        val peer = PeerId.parse("remote"); val owner = PluginInstanceId.new(); val session = registry.open(peer, owner)
        session.attachBusiness(owner, BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1)), ChannelId.parse("audio/primary"))
        assertTrue(runCatching { host.shutdown() }.isFailure); assertEquals(PeerSessionPhase.Closing, session.getSnapshot().phase)
        assertEquals(1, session.getSnapshot().businesses.size); assertEquals(PluginRuntimeState.ReleaseFailed, host.snapshots.single().state)
    }
    private class Reader : IPlugin {
        var id = PluginInstanceId.new(); lateinit var directory: ISessionDirectory
        override suspend fun initialize(context: IPluginContext) {
            id = context.instanceId; directory = context.services.acquire(CapabilityId.parse("session.directory"), ISessionDirectory::class.java).service
        }
        override suspend fun release() {}
    }
}
