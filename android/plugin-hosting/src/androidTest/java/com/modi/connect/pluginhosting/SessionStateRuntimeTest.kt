package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.StatePeerMemoryStore
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.peers.PeerDirectoryPlugin
import com.modi.connect.core.peers.PeerTrustState
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.UUID

/** Real ART and private test-app storage. Controlled connection lifecycle, not radio or dual-device I/O. */
@RunWith(AndroidJUnit4::class)
class SessionStateRuntimeTest {
    @Test fun peerCoreUsesDurablePolicyWithoutRestoringDiscoveryOnART(): Unit = runBlocking {
        val root = testRoot(); val peer = PeerId.parse("remote")
        try {
            NextCoreStateStore.open(root).use { store ->
                val directory = PeerDirectory(StatePeerMemoryStore(store)); val core = PeerDirectoryPlugin(directory)
                val host = PluginRuntimeHost(listOf(HostPluginDefinition(PeerDirectoryPlugin.declaration, { core })))
                try {
                    host.initialize(); directory.rememberPeer(peer, "Phone"); directory.revokePeer(peer)
                    directory.openSource(TransportProviderId.parse("test.offline")).use { it.observe("one", 1, TransportEndpoint.parse("opaque:new"), "Phone", peer) }
                    assertEquals(PeerTrustState.Revoked, directory.getSnapshot().peers.single().trust)
                } finally { host.shutdown() }
            }
            NextCoreStateStore.open(root).use { store ->
                val facts = PeerDirectory(StatePeerMemoryStore(store)).getSnapshot(); assertEquals(PeerTrustState.Revoked, facts.peers.single().trust)
                assertTrue(facts.observations.isEmpty()); assertTrue(facts.targets.isEmpty())
            }
        } finally { root.deleteRecursively() }
    }
    @Test fun sessionPluginAndTwoConsumersRespectIndependentOwnershipOnART(): Unit = runBlocking {
        assertEquals("0.1.5", PluginApiMetadata.version)
        val peer = PeerId.parse("remote"); val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions)
        val core = SessionDirectoryPlugin(sessions, pool); val a = Reader(); val b = Reader()
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { core })))
        fun declaration(id: String) = PluginManifest(PluginId.parse(id), "test.publisher", "0.1.0", "^0.1.5", roles = listOf(PluginRole.Business),
            serviceDependencies = listOf("session.directory", "session.updates").map { ServiceDependency(CapabilityId.parse(it), "^0.1.0") })
        val first = declaration("test.activity-a"); val second = declaration("test.activity-b")
        try {
            host.registerExternal(HostPluginDefinition(first, { a })); host.registerExternal(HostPluginDefinition(second, { b }))
            host.initialize(); host.activateExternal(first.id); host.activateExternal(second.id)
            val session = sessions.open(peer, PluginInstanceId.new()); val wire = Wire(); val owner = pool.register(peer, wire)
            suspend fun bind(client: Reader, channel: String) {
                val request = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1)); val id = ChannelId.parse(channel)
                session.attachBusiness(client.context.instanceId, request, id)
                client.context.resources.defer { session.detachBusiness(client.context.instanceId, request.id, request.generation, id) }
                owner.acquire(client.context.resources, session, client.context.instanceId, request, CapabilityId.parse("test.activity"))
            }
            bind(a, "audio/primary"); bind(b, "file/primary")
            withTimeout(5000) { a.updated.await(); b.updated.await() }
            assertEquals(1, a.query.service.getSnapshot().sessions.single().businesses.size)
            assertEquals(1, b.query.service.getSnapshot().sessions.single().businesses.size)
            val cached = a.query.service; host.deactivateExternal(first.id)
            assertThrows(ServiceAccessException::class.java) { cached.getSnapshot() }
            assertEquals(0, wire.closes); assertEquals(1, session.getSnapshot().businesses.size)
            host.deactivateExternal(second.id); assertEquals(1, wire.closes); assertTrue(session.getSnapshot().connections.isEmpty())
            host.shutdown(); assertTrue(sessions.getSnapshot().sessions.isEmpty())
        } finally { host.shutdown() }
    }
    @Test fun stateAtomicMoveAndDurableRetryBudgetRunOnAndroidFilesystem() {
        val root = testRoot()
        try {
            var local = ""
            repeat(5) { index -> NextCoreStateStore.open(root).use { store ->
                if (index == 0) {
                    local = store.getSnapshot().localPeer; store.remember(PeerId.parse("remote"), "Phone")
                    store.beginManualRecovery("connection.primary", PeerId.parse("remote"), TransportProviderId.parse("community.wan"))
                }
                assertEquals(local, store.getSnapshot().localPeer); assertNotNull(store.tryReserveAttempt("connection.primary"))
                assertEquals(index + 1, store.getSnapshot().recoveries.single().attempts)
            } }
            NextCoreStateStore.open(root).use { store ->
                assertNull(store.tryReserveAttempt("connection.primary")); assertTrue(store.tryClaimExhaustedNotification("connection.primary"))
            }
            NextCoreStateStore.open(root).use { assertFalse(it.tryClaimExhaustedNotification("connection.primary")) }
        } finally { root.deleteRecursively() }
    }
    @Test fun corruptIdentityOnARTIsRetainedWithoutSilentRegeneration() {
        val root = testRoot()
        try {
            NextCoreStateStore.open(root).close(); val file = File(root, "nextcore2/state.json"); file.writeText("{invalid-state")
            assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure); assertEquals("{invalid-state", file.readText())
        } finally { root.deleteRecursively() }
    }
    @Test fun linkedDirectoryInsideTrustedProfileIsRejectedOnART() {
        val root = testRoot(); val outside = testRoot()
        try {
            java.nio.file.Files.createSymbolicLink(File(root, "nextcore2").toPath(), outside.toPath())
            assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure)
            assertTrue(outside.listFiles()!!.isEmpty())
        } finally {
            java.nio.file.Files.deleteIfExists(File(root, "nextcore2").toPath()); root.deleteRecursively(); outside.deleteRecursively()
        }
    }
    // Context's /data/user/0 is an OS alias. The platform host resolves its trusted root once;
    // storage still rejects links in/under that root rather than canonicalizing arbitrary child paths.
    private fun testRoot(): File {
        val provided = InstrumentationRegistry.getInstrumentation().targetContext.cacheDir
        val canonical = provided.canonicalFile
        android.util.Log.i("NC2StateProbe", "providedRoot=${provided.path}; canonicalRoot=${canonical.path}")
        return File(canonical, "p06-state-" + UUID.randomUUID()).also { check(it.mkdir()) }
    }
    private class Reader : IPlugin {
        lateinit var context: IPluginContext; lateinit var query: IServiceLease<ISessionDirectory>; lateinit var updates: IServiceLease<ISessionUpdates>
        val updated = CompletableDeferred<Unit>()
        override suspend fun initialize(context: IPluginContext) {
            this.context = context; query = context.services.acquire(CapabilityId.parse("session.directory"), ISessionDirectory::class.java)
            updates = context.services.acquire(CapabilityId.parse("session.updates"), ISessionUpdates::class.java)
            updates.service.subscribe { snapshot -> if (snapshot.sessions.any { it.businesses.isNotEmpty() }) updated.complete(Unit) }
        }
        override suspend fun release() { updates.release(); query.release() }
    }
    private class Wire : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.offline"), TransportDeliveryMode.Message, 1024)
        override var state = TransportConnectionState.Connected; var closes = 0
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Lifecycle fixture only")
        override fun receive(): Flow<ByteArray> = error("Lifecycle fixture only")
    }
}
