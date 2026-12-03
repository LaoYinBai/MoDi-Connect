package com.modi.connect.platform.runtime

import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.ui.model.*
import kotlinx.coroutines.*
import kotlinx.coroutines.test.setMain
import kotlinx.coroutines.test.resetMain
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files

class NextCoreAndroidClientTest {
    @OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
    @Test fun `official and independent UI use the same actual product backend without owning its lifetime`() = runBlocking {
        Dispatchers.setMain(Dispatchers.Unconfined)
        val directory = Files.createTempDirectory("nextcore-ui-product").toFile()
        lateinit var product: NextCoreProductComposition
        val client = NextCoreAndroidClient(null) { product }
        val official = com.modi.connect.ui.hosting.OfficialAndroidUiPlugin()
        val alternate = community.example.modi.ui.AlternateAndroidUiPlugin()
        product = NextCoreProductComposition.open(directory, listOf(
            HostPluginDefinition(NextCoreAndroidClient.declaration, { client }),
            HostPluginDefinition(com.modi.connect.ui.hosting.OfficialAndroidUiPlugin.declaration, { official }),
            HostPluginDefinition(community.example.modi.ui.AlternateAndroidUiPlugin.declaration, { alternate })))
        val platform = java.lang.reflect.Proxy.newProxyInstance(javaClass.classLoader, arrayOf(com.modi.connect.ui.android.IAndroidUiPlatform::class.java)) { _, _, _ -> error("No platform operation expected before rendering") } as com.modi.connect.ui.android.IAndroidUiPlatform
        try {
            product.initialize()
            val first = official.mount(client, platform); first.unmount()
            assertEquals(.4f, client.setStreamVolume(.4f))
            val second = alternate.mount(client, platform); second.unmount()
            assertEquals(.6f, client.setStreamVolume(.6f))
            assertTrue(product.host.coreBootstrapSucceeded)
            assertNotNull(client.connections); assertNotNull(client.businessInstances)
            assertTrue(client.audioStates.value.statusMessage.contains("协议"))
        } finally { product.shutdown(); check(directory.deleteRecursively()); Dispatchers.resetMain() }
    }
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
            val expected = if (java.lang.Boolean.getBoolean("modi.protocol.integration")) {
                "操作失败：IllegalArgumentException"
            } else "当前协议制品尚未启用 NextCore 会话"
            assertEquals(expected, client.audioStates.value.statusMessage)
            assertNull(product.audioClient.prepared); assertFalse(client.hasMediaProjection)
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty())
            assertEquals(.4f, client.setStreamVolume(.4f))
            assertEquals(.4f, client.audioStates.value.streamVolume)
        } finally { product.shutdown(); check(directory.deleteRecursively()) }
    }
    @Test fun `starting USB without an explicit target shows the required action before preparing audio`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-usb-no-target").toFile()
        lateinit var product: NextCoreProductComposition
        val client = NextCoreAndroidClient(null) { product }
        product = NextCoreProductComposition.open(directory, listOf(HostPluginDefinition(NextCoreAndroidClient.declaration, { client })))
        try {
            product.initialize()
            client.selectLink(LinkChoice.USB)
            val request = client.currentStartRequest()
            assertEquals(LinkChoice.USB, client.audioStates.value.link.selected)
            assertFalse(client.prepareStart(request))
            assertEquals("请明确选择目标设备或扫描连接邀请", client.audioStates.value.statusMessage)
            assertTrue(product.sessions.getSnapshot().sessions.isEmpty())
            assertNull(product.audioClient.prepared)
            assertFalse(client.hasMediaProjection)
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
