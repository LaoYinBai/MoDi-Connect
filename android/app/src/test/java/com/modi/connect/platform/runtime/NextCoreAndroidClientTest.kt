package com.modi.connect.platform.runtime

import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.ui.model.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files

class NextCoreAndroidClientTest {
    @Test fun `real client plugin uses product state and missing protocol cannot prepare capture or authenticate an invitation`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-client-test").toFile()
        lateinit var product: NextCoreProductComposition
        val client = NextCoreAndroidClient(null) { product }
        product = NextCoreProductComposition.open(directory, listOf(HostPluginDefinition(NextCoreAndroidClient.declaration, { client })))
        try {
            product.initialize()
            assertNotNull(client.connections)
            assertNotNull(client.businessInstances)
            assertTrue(product.host.snapshots.any { it.id == NextCoreAndroidClient.declaration.id && it.protectedCore })
            assertTrue(client.audioStates.value.statusMessage.contains("协议"))
            assertFalse(client.prepareStart(client.currentStartRequest()))
            client.applyInvitation("opaque-invitation")
            assertTrue(client.audioStates.value.statusMessage.contains("协议"))
            assertNull(product.audioClient.prepared); assertFalse(client.hasMediaProjection)
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty())
            assertEquals(.4f, client.setStreamVolume(.4f))
            assertEquals(.4f, client.audioStates.value.streamVolume)
        } finally { product.shutdown(); check(directory.deleteRecursively()) }
    }
    @Test fun `repeated explicit selection retires command scopes and never trial connects nearby devices`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-client-budget").toFile()
        lateinit var product: NextCoreProductComposition
        val client = NextCoreAndroidClient(null) { product }
        product = NextCoreProductComposition.open(directory, listOf(HostPluginDefinition(NextCoreAndroidClient.declaration, { client })))
        try {
            product.initialize()
            repeat(300) { client.selectLink(if (it % 2 == 0) LinkChoice.BLUETOOTH else LinkChoice.HOME) }
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty()); assertNull(product.audioClient.prepared)
            assertFalse(client.hasMediaProjection)
        } finally { product.shutdown(); check(directory.deleteRecursively()) }
    }
    @Test fun `replacing explicit LAN target clears the old confirmation instead of exhausting caller budget`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-client-targets").toFile()
        lateinit var product: NextCoreProductComposition; val client = NextCoreAndroidClient(null) { product }
        product = NextCoreProductComposition.open(directory, listOf(HostPluginDefinition(NextCoreAndroidClient.declaration, { client })))
        try {
            product.initialize(); val source = product.peers.openSource(com.modi.connect.core.plugins.TransportProviderId.parse("transport.lan"))
            source.observe("target", 1, com.modi.connect.core.connectivity.TransportEndpoint.parse("udp://127.0.0.1:5000"), "Local candidate", null)
            repeat(150) { client.selectLanDevice(LanDeviceUiModel("Local candidate", "127.0.0.1", 5000)) }
            assertTrue(product.peers.getSnapshot().targets.size <= 1); assertTrue(product.sessions.getSnapshot().sessions.isEmpty()); source.close()
        } finally { product.shutdown(); check(directory.deleteRecursively()) }
    }
}
