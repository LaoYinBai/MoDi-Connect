package com.modi.connect.platform.runtime

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.peers.IPeerDirectory
import com.modi.connect.core.sessions.ISessionDirectory
import com.modi.connect.runtime.HostPluginDefinition

class NextCoreProductCompositionTest {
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
