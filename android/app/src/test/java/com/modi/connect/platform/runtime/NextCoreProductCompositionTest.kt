package com.modi.connect.platform.runtime

import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.async
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.peers.IPeerDirectory
import com.modi.connect.core.sessions.ISessionDirectory
import com.modi.connect.runtime.HostPluginDefinition

class NextCoreProductCompositionTest {
    @Test fun `shutdown cancels initializing plugin before joining product initialization`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product-shutdown").toFile()
        val product = NextCoreProductComposition.open(directory)
        val entered = kotlinx.coroutines.CompletableDeferred<Unit>()
        val manifest = PluginManifest(id = PluginId.parse("test.cancel-start"), publisher = "test", version = "0.1.0", apiRange = "*", roles = listOf(PluginRole.CoreService))
        val plugin = object : IPlugin {
            override suspend fun initialize(context: IPluginContext) { entered.complete(Unit); kotlinx.coroutines.awaitCancellation() }
            override suspend fun release() { }
        }
        product.host.registerExternal(HostPluginDefinition(manifest, { plugin }), activateAtStartup = true)
        val initialization = kotlinx.coroutines.CoroutineScope(coroutineContext).async { product.initialize() }
        kotlinx.coroutines.withTimeout(3000) { entered.await() }
        var passed = false
        try { kotlinx.coroutines.withTimeout(3000) { product.shutdown() }; initialization.await(); passed = true }
        finally { kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) { product.host.shutdown(); product.shutdown() }; if (passed) removeOwned(directory) }
    }

    @Test fun `real product owns protected audio contract and unbound Start cannot capture`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product-audio").toFile(); val product = NextCoreProductComposition.open(directory)
        try {
            product.initialize()
            assertTrue(product.host.snapshots.any { it.id.value == "builtin.audio.capture-owner" && it.protectedCore && it.state == com.modi.connect.runtime.PluginRuntimeState.Initialized })
            assertTrue(product.host.snapshots.any { it.id.value == "builtin.business.audio" && it.protectedCore && it.state == com.modi.connect.runtime.PluginRuntimeState.Initialized })
            assertTrue(product.host.getPublishedCapabilities().any { it.capabilityId.value == "business.audio.send" && it.contractVersion == "0.1.0" })
            val audio = product.host.createBusiness(PluginId.parse("builtin.business.audio"), BusinessScope.forPeer(PeerId.parse("not-connected")))
            assertTrue(runCatching { audio.start() }.isFailure); audio.stop(); assertTrue(product.sessions.getSnapshot().sessions.isEmpty())
        } finally { product.shutdown(); removeOwned(directory) }
    }
    @Test fun `real product core session rejects missing approved protocol and cleans only its attempt`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product").toFile(); val product = NextCoreProductComposition.open(directory)
        try {
            product.initialize(); val peer = PeerId.parse("remote"); val wire = AdmissionWire()
            val error = runCatching { product.sessionControl.openRegisteredConnection(product.connections.register(peer, wire), peer) }.exceptionOrNull()
            assertTrue(error is com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException)
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty()); assertTrue(product.sessionControl.getProtocolSessions().isEmpty())
            assertEquals(1, wire.closes); assertTrue(product.host.coreBootstrapSucceeded)
        } finally { product.shutdown(); removeOwned(directory) }
    }
    private class AdmissionWire : com.modi.connect.core.transports.ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = com.modi.connect.core.transports.TransportProviderDescriptor(TransportProviderId.parse("test.wan"),
            com.modi.connect.core.transports.TransportDeliveryMode.Message, 1024)
        override var state = com.modi.connect.core.transports.TransportConnectionState.Connected
        var closes = 0
        override suspend fun send(payload: ByteArray): com.modi.connect.core.transports.TransportSendReceipt = error("Missing protocol must not send")
        override fun receive(): kotlinx.coroutines.flow.Flow<ByteArray> = error("Missing protocol must not receive")
        override suspend fun close() { closes++; state = com.modi.connect.core.transports.TransportConnectionState.Closed }
    }
    @Test fun `public data service is scoped private and durable without exposing a host path`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product").toFile()
        var current: NextCoreProductComposition? = null
        try {
            val first = NextCoreProductComposition.open(directory); current = first
            val a = DataConsumer("test.data-a", 10); val b = DataConsumer("test.data-b", 20)
            first.host.registerExternal(HostPluginDefinition(a.manifest, { a })); first.host.registerExternal(HostPluginDefinition(b.manifest, { b }))
            first.initialize(); first.host.activateExternal(a.manifest.id); first.host.activateExternal(b.manifest.id)
            assertArrayEquals(byteArrayOf(10), a.seen); assertArrayEquals(byteArrayOf(20), b.seen)
            first.host.deactivateExternal(a.manifest.id)
            assertTrue(runCatching { a.data!!.read("state") }.exceptionOrNull() is ServiceAccessException)
            assertArrayEquals(byteArrayOf(20), b.data!!.read("state")); first.shutdown(); current = null
            val pending = java.io.File(directory, "nextcore2/plugins/data/test.data-a/.pending-" + java.util.UUID.randomUUID().toString().replace("-", ""))
            pending.writeText("interrupted and unselected")
            val next = NextCoreProductComposition.open(directory); current = next
            val reader = DataConsumer("test.data-a", null); next.host.registerExternal(HostPluginDefinition(reader.manifest, { reader }))
            next.initialize(); next.host.activateExternal(reader.manifest.id)
            assertArrayEquals(byteArrayOf(10), reader.seen); assertFalse(pending.exists())
            assertTrue(next.host.snapshots.single { it.id.value == "core.plugin-data" }.protectedCore)
        } finally { current?.shutdown(); removeOwned(directory) }
    }
    private class DataConsumer(id: String, private val initial: Byte?) : IPlugin {
        val manifest = PluginManifest(PluginId.parse(id), "test.publisher", "0.1.0", "^0.1.7", roles = listOf(PluginRole.Business),
            serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("plugin.data"), "^0.1.0")))
        var data: IPluginDataStore? = null
        var seen: ByteArray? = null
        override suspend fun initialize(context: IPluginContext) {
            val borrowed = context.services.acquire(CapabilityId.parse("plugin.data"), IPluginDataStore::class.java).service
            data = borrowed; initial?.let { borrowed.write("state", byteArrayOf(it)) }; seen = borrowed.read("state")
        }
        override suspend fun release() = Unit
    }
    @Test fun `external SDK consumer sees actual directories but publisher claim grants no core authority`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product").toFile()
        val product = NextCoreProductComposition.open(directory)
        try {
            product.peers.rememberPeer(PeerId.parse("peer-from-nextcore"), "explicit local memory")
            var seen: String? = null
            val cap = CapabilityId.parse("peer.directory"); val sessions = CapabilityId.parse("session.directory")
            val manifest = PluginManifest(PluginId.parse("test.directory-reader"), "modi.core", "0.1.0", "*",
                roles = listOf(PluginRole.CoreService), serviceDependencies = listOf(ServiceDependency(cap, "*"), ServiceDependency(sessions, "*")))
            val reader = object : IPlugin {
                override suspend fun initialize(context: IPluginContext) {
                    val peers = context.services.acquire(cap, IPeerDirectory::class.java)
                    val active = context.services.acquire(sessions, ISessionDirectory::class.java)
                    try { seen = peers.service.getSnapshot().peers.single().id.value; assertTrue(active.service.getSnapshot().sessions.isEmpty()) }
                    finally { active.release(); peers.release() }
                }
                override suspend fun release() = Unit
            }
            product.host.registerExternal(HostPluginDefinition(manifest, { reader }))
            product.initialize(); product.host.activateExternal(manifest.id)
            assertEquals("peer-from-nextcore", seen)
            assertFalse(product.host.snapshots.single { it.id == manifest.id }.protectedCore)
        } finally { product.shutdown(); removeOwned(directory) }
    }

    @Test fun `headless product owns real protected peer and session plugins`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product").toFile()
        val product = NextCoreProductComposition.open(directory)
        try {
            product.initialize()
            assertTrue(product.host.coreBootstrapSucceeded)
            assertTrue(product.host.snapshots.single { it.id.value == "core.peers" }.protectedCore)
            assertTrue(product.host.snapshots.single { it.id.value == "core.sessions" }.protectedCore)
            assertTrue(product.host.snapshots.single { it.id.value == "core.protocol" }.protectedCore)
            val integration = java.lang.Boolean.getBoolean("modi.protocol.integration")
            val protocol = product.protocol.getSnapshot()
            assertEquals(if (integration) "0.2.0-alpha.1" else "0.1.1", protocol.artifactVersion)
            assertEquals(if (integration) listOf("protocol.native-abi1", "protocol.invitation-preview") else listOf("protocol.legacy-codec"),
                protocol.supportedFeatures.map { it.capabilityId.value })
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty())
        } finally { product.shutdown(); removeOwned(directory) }
    }
    @Test fun `single owned nextcore profile preserves identity and ignores legacy config`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-product").toFile()
        directory.resolve("config.json").writeText("{\"legacyTrustedPeer\":\"never-import\"}")
        val product = NextCoreProductComposition.open(directory)
        val identity = product.localPeer
        assertTrue(runCatching { NextCoreProductComposition.open(directory) }.isFailure)
        product.initialize(); product.shutdown(); product.shutdown()
        val reopened = NextCoreProductComposition.open(directory)
        try {
            assertEquals(identity, reopened.localPeer)
            assertTrue(reopened.state.getSnapshot().peers.isEmpty())
            assertTrue(directory.resolve("config.json").isFile)
        } finally { reopened.shutdown(); removeOwned(directory) }
    }
    private fun removeOwned(directory: java.io.File) {
        val target = directory.toPath().toRealPath()
        check(target.parent == java.nio.file.Path.of(System.getProperty("java.io.tmpdir")).toRealPath())
        check(target.fileName.toString().startsWith("nextcore-product"))
        check(directory.deleteRecursively())
    }
}
