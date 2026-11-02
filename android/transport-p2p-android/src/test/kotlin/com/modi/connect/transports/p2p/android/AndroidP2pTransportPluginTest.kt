package com.modi.connect.transports.p2p.android

import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import com.modi.connect.transports.p2p.P2pTransportPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test
import java.net.*

class AndroidP2pTransportPluginTest {
    @Test fun `root init is passive and borrowed Group is never removed while independent UDP works`() = runBlocking { withTimeout(5000) {
        val native = Native().also { it.group = group("borrowed") }; val plugin = AndroidP2pTransportPlugin(native, 0)
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(P2pTransportPlugin.declaration, { plugin }))); host.initialize(); assertEquals(0, native.observations); assertEquals(0, native.creates)
        val endpoint = plugin.prepareLocalEndpoints().single(); val port = URI(endpoint.value).port
        DatagramSocket().use { sender -> sender.send(DatagramPacket(byteArrayOf(2, 4), 2, InetAddress.getLoopbackAddress(), port)); val wire = plugin.accept().first(); assertEquals(byteArrayOf(2, 4).toList(), wire.receive().first().toList()); wire.close() }
        host.shutdown(); assertEquals(0, native.removes); assertTrue(native.closed)
    } }
    @Test fun `created exact Group is removed only after own resources stop`() = runBlocking { withTimeout(5000) {
        val native = Native(); val plugin = AndroidP2pTransportPlugin(native, 0); val host = PluginRuntimeHost(listOf(HostPluginDefinition(P2pTransportPlugin.declaration, { plugin })))
        host.initialize(); plugin.prepareLocalEndpoints(); assertEquals(1, native.creates); host.shutdown(); assertEquals(1, native.removes); assertTrue(native.closed)
    } }
    @Test fun `changed Group refuses removal and reports incomplete cleanup`() = runBlocking { withTimeout(5000) {
        val native = Native(); val plugin = AndroidP2pTransportPlugin(native, 0); val host = PluginRuntimeHost(listOf(HostPluginDefinition(P2pTransportPlugin.declaration, { plugin })))
        host.initialize(); plugin.prepareLocalEndpoints(); native.group = group("someone-else")
        assertTrue(runCatching { host.shutdown() }.isFailure); assertEquals(0, native.removes); assertFalse(native.closed)
    } }
    @Test fun `unknown creation outcome is not treated as absent successful cleanup`() = runBlocking { withTimeout(5000) {
        val native = Native().also { it.unknown = true }; val plugin = AndroidP2pTransportPlugin(native, 0)
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(P2pTransportPlugin.declaration, { plugin }))); host.initialize()
        assertTrue(runCatching { plugin.prepareLocalEndpoints() }.isFailure); assertTrue(runCatching { host.shutdown() }.isFailure); assertEquals(0, native.removes); assertFalse(native.closed)
    } }
    private fun group(id: String) = AndroidP2pGroupSnapshot("127.0.0.1", true, id)
    private inner class Native : IAndroidP2pGroupOperations {
        var group: AndroidP2pGroupSnapshot? = null; var unknown = false; var observations = 0; var creates = 0; var removes = 0; var closed = false
        override suspend fun observe(): AndroidP2pGroupSnapshot? { observations++; return group }
        override suspend fun create() { creates++; if (unknown) throw P2pCreateOutcomeUnknownException(IllegalStateException("fixture")); group = group("owned") }
        override suspend fun remove() { removes++; group = null }
        override fun close() { closed = true }
    }
}
