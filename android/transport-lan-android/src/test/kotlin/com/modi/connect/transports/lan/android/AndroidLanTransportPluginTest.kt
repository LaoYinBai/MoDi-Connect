package com.modi.connect.transports.lan.android

import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.lan.LanTransportPlugin
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.net.*

class AndroidLanTransportPluginTest {
    @Test fun `pending NSD cannot block root or explicit UDP transfer`() = runBlocking { withTimeout(5000) {
        val api = Native(); val plugin = AndroidLanTransportPlugin(LanTransportPlugin("127.0.0.1", 0), AndroidLanDiscovery(api))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(LanTransportPlugin.declaration, { plugin }))); host.initialize(); api.entered.await()
        try {
            assertEquals(LanDiscoveryState.Starting, plugin.discoveryState)
            DatagramSocket(0, InetAddress.getLoopbackAddress()).use { receiver ->
                receiver.soTimeout = 2000
                val wire = plugin.connect(TransportConnectRequest(PeerId.parse("remote"), TransportEndpoint.parse("udp://127.0.0.1:${receiver.localPort}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1)))
                wire.send(byteArrayOf(1, 2, 3)); val packet = DatagramPacket(ByteArray(8), 8); withContext(Dispatchers.IO) { receiver.receive(packet) }; assertEquals(3, packet.length); wire.close()
            }
        } finally { api.events!!.onDiscoveryStarted("_modi._udp."); host.shutdown() }
    } }
    @Test fun `missing NSD terminal callback fails shutdown and still closes UDP`() = runBlocking {
        withTimeout(5_000) {
            val api = Native(completeStop = false)
            val plugin = AndroidLanTransportPlugin(
                LanTransportPlugin("127.0.0.1", 0), AndroidLanDiscovery(api), nativeCleanupTimeoutMillis = 100,
            )
            val host = PluginRuntimeHost(listOf(HostPluginDefinition(LanTransportPlugin.declaration, { plugin })))
            host.initialize()
            api.entered.await()
            val events = checkNotNull(api.events)
            events.onDiscoveryStarted("_modi._udp.")
            val port = checkNotNull(plugin.listeningPort)
            try {
                val failure = runCatching { host.shutdown() }.exceptionOrNull()
                assertTrue(failure is OwnedCleanupException)
                assertEquals(PluginRuntimeState.ReleaseFailed, host.snapshots.single().state)
                assertEquals(LanDiscoveryState.Closing, plugin.discoveryState)
                DatagramSocket(port, InetAddress.getLoopbackAddress()).use { assertTrue(it.isBound) }
            } finally {
                events.onDiscoveryStopped("_modi._udp.")
            }
            assertEquals(LanDiscoveryState.Closed, plugin.discoveryState)
        }
    }

    private class Native(private val completeStop: Boolean = true) : ILanNsdOperations {
        val entered = CompletableDeferred<Unit>(); var events: NsdManager.DiscoveryListener? = null
        override fun discover(events: NsdManager.DiscoveryListener) { this.events = events; entered.complete(Unit) }
        override fun stop(events: NsdManager.DiscoveryListener) {
            if (completeStop) events.onDiscoveryStopped("_modi._udp.")
        }
        override fun resolve(service: NsdServiceInfo, result: NsdManager.ResolveListener) { error("No candidate resolution expected") }
    }
}
