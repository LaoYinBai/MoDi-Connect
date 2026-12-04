package com.modi.connect.pluginhosting

import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.transports.lan.android.*
import com.modi.connect.transports.lan.LanTransportPlugin
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.runtime.HostPluginDefinition
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.ExecutionGeneration
import com.modi.connect.core.transports.TransportConnectRequest
import com.modi.connect.core.transports.ConnectionIntent
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.net.InetAddress

@RunWith(AndroidJUnit4::class)
class LanNsdRuntimeTest {
    @Test fun nativeResolvedServiceTypeWithLeadingDotMatchesItsOriginalDiscoveryTicket(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        api.events.onServiceFound(service("one", 1))
        api.resolves.single().second.onServiceResolved(service("one", 2222).apply { serviceType = "._modi._udp" })
        try { assertEquals("udp://127.0.0.1:2222", discovery.discover().single().endpoint.value) }
        finally { val close = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }; api.events.onDiscoveryStopped("_modi._udp."); close.await() }
    }
    @Test fun duplicateServiceFoundWithoutLossDoesNotInvalidateInFlightLookupOrQueueBurst(): Unit = runBlocking {
        var nowNanos = 1_000_000_000L
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api) { nowNanos }
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        try {
            api.events.onServiceFound(service("one", 1))
            api.events.onServiceFound(service("one", 1))
            assertEquals(1, api.resolves.size)
            api.resolves[0].second.onServiceResolved(service("one", 2222).apply { serviceType = "._modi._udp" })
            assertEquals("udp://127.0.0.1:2222", discovery.discover().single().endpoint.value)
            assertEquals(1, api.resolves.size)
            nowNanos += 500_000_000L
            api.events.onServiceFound(service("one", 1))
            assertEquals(1, api.resolves.size)
            nowNanos += 2_500_000_000L
            api.events.onServiceFound(service("one", 3))
            assertEquals(2, api.resolves.size)
            api.resolves[1].second.onServiceResolved(service("one", 3333).apply { serviceType = "._modi._udp" })
            assertEquals("udp://127.0.0.1:3333", discovery.discover().single().endpoint.value)
        } finally {
            val close = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }
            api.events.onDiscoveryStopped("_modi._udp.")
            while (!close.isCompleted && api.resolves.isNotEmpty()) {
                val last = api.resolves.removeAt(api.resolves.lastIndex)
                last.second.onResolveFailed(last.first, 0)
            }
            withTimeout(2_000) { close.await() }
        }
    }
    @Test fun repeatedActualHostStartAndShutdownWithSelfAdvertisementConvergesCleanly(): Unit = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        repeat(4) { round ->
            val name = "modi-nc2-r$round-" + java.util.UUID.randomUUID().toString().take(8)
            val plugin = AndroidLanTransportPlugin(context, "0.0.0.0", 0, name)
            val host = PluginRuntimeHost(listOf(HostPluginDefinition(LanTransportPlugin.declaration, { plugin })))
            try {
                withTimeout(10_000) { host.initialize() }
                withTimeout(10_000) {
                    while (plugin.advertisedName == null) delay(20)
                }
                delay(300)
            } finally {
                withTimeout(10_000) { host.shutdown() }
            }
            assertEquals(LanDiscoveryState.Closed, plugin.discoveryState)
            assertEquals(LanAdvertisementState.Closed, plugin.advertisementState)
        }
    }
    @Test fun advertisementWaitsForRegistrationThenUnregistersBeforeReportingClosed(): Unit = runBlocking {
        val api = FakeRegistration(); val ad = AndroidLanAdvertisement(api, "modi-nc2-ad", 31234)
        val start = async(start = CoroutineStart.UNDISPATCHED) { runCatching { ad.start() } }
        val stop = async(start = CoroutineStart.UNDISPATCHED) { ad.close() }
        assertEquals(0, api.unregistrations); assertFalse(stop.isCompleted)
        api.events.onServiceRegistered(service("modi-nc2-ad-renamed", 31234)); assertEquals(1, api.unregistrations)
        assertFalse(stop.isCompleted); api.events.onServiceUnregistered(service("modi-nc2-ad-renamed", 31234))
        stop.await(); assertTrue(start.await().isFailure); assertEquals(LanAdvertisementState.Closed, ad.state)
    }
    @Test fun failedAdvertisementUnregisterIsNotReportedReleased(): Unit = runBlocking {
        val api = FakeRegistration(); val ad = AndroidLanAdvertisement(api, "modi-nc2-ad", 31234)
        val start = async(start = CoroutineStart.UNDISPATCHED) { ad.start() }; api.events.onServiceRegistered(service("modi-nc2-ad", 31234)); start.await()
        val stop = async(start = CoroutineStart.UNDISPATCHED) { runCatching { ad.close() } }
        api.events.onUnregistrationFailed(service("modi-nc2-ad", 31234), 0)
        assertTrue(stop.await().isFailure); assertEquals(LanAdvertisementState.ReleaseFailed, ad.state)
    }
    @Test fun actualAndroidRegistrationResolvesMetadataAndExplicitPeerFixtureCanExchangeRawBytes(): Unit = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val name = "modi-nc2-" + java.util.UUID.randomUUID().toString().take(12)
        val plugin = AndroidLanTransportPlugin(context, "0.0.0.0", 0, name); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(LanTransportPlugin.declaration, { plugin }))
        try {
            withTimeout(10000) { host.initialize() }
            val observation = withTimeout(10000) {
                var found = plugin.discover().firstOrNull { it.displayName == plugin.advertisedName }
                while (found == null) { delay(20); found = plugin.discover().firstOrNull { it.displayName == plugin.advertisedName } }
                found
            }
            assertTrue(observation.endpoint.value.endsWith(":${plugin.listeningPort}"))
            android.util.Log.i("MoDiLanPeer", "Self metadata resolved")
            // Optional physical-PC integration. The runner explicitly supplies BOTH the known name and endpoint;
            // discovering arbitrary services never authorizes connection and this is not a MoDi handshake.
            val args = InstrumentationRegistry.getArguments()
            val fixtureName = args.getString("lanFixtureName"); val fixtureEndpoint = args.getString("lanFixtureEndpoint")
            if (fixtureName != null || fixtureEndpoint != null) {
                require(fixtureName != null && fixtureEndpoint != null)
                android.util.Log.i("MoDiLanPeer", "Explicit PC fixture lookup begins")
                val target = withTimeout(10000) {
                    var found = plugin.discover().firstOrNull { it.displayName == fixtureName }
                    while (found == null) { delay(20); found = plugin.discover().firstOrNull { it.displayName == fixtureName } }
                    found
                }
                assertEquals(fixtureEndpoint, target.endpoint.value)
                android.util.Log.i("MoDiLanPeer", "Explicit PC fixture endpoint matched")
                val wire = plugin.connect(TransportConnectRequest(PeerId.parse("fixture.desktop"), TransportEndpoint.parse(fixtureEndpoint),
                    ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1)))
                android.util.Log.i("MoDiLanPeer", "Explicit PC fixture raw socket created")
                try {
                    wire.send(byteArrayOf(1, 2, 3, 4, 5, 6))
                    android.util.Log.i("MoDiLanPeer", "Explicit PC fixture raw TX local completion")
                    assertArrayEquals(byteArrayOf(6, 5, 4, 3, 2, 1), withTimeout(10000) { wire.receive().first() })
                    android.util.Log.i("MoDiLanPeer", "Explicit PC fixture: raw LAN TX/RX passed; no protocol authentication claimed")
                } finally { wire.close() }
            }
        } finally { withTimeout(10000) { host.shutdown() } }
        assertEquals(LanAdvertisementState.Closed, plugin.advertisementState)
    }
    @Test fun actualHostOwnsAndroidDiscoveryAndTransportAndCannotHotUnloadThem(): Unit = runBlocking {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val plugin = AndroidLanTransportPlugin(context, "127.0.0.1", 0); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(LanTransportPlugin.declaration, { plugin }))
        try {
            withTimeout(10000) { host.initialize(); plugin.discover() }
            assertEquals(LanDiscoveryState.Active, plugin.discoveryState)
            assertTrue(runCatching { host.deactivateExternal(LanTransportPlugin.declaration.id) }.isFailure)
            val port = plugin.listeningPort!!
            withTimeout(10000) { host.shutdown() }; assertEquals(LanDiscoveryState.Closed, plugin.discoveryState)
            java.net.DatagramSocket(java.net.InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port)).close()
        } finally { withTimeout(10000) { host.shutdown() } }
    }
    @Test fun cancelledCloseWaitDoesNotAbandonOwnedNativeStop(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        val stop = launch(start = CoroutineStart.UNDISPATCHED) { discovery.close() }; stop.cancelAndJoin()
        assertEquals(LanDiscoveryState.Closing, discovery.state)
        api.events.onDiscoveryStopped("_modi._udp."); discovery.close()
        assertEquals(LanDiscoveryState.Closed, discovery.state); assertEquals(1, api.stops)
    }
    @Test fun shutdownWaitsForNativeStopAndOutstandingResolutionAndRejectsLateObservations(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }
        assertEquals(1, api.starts); api.events.onDiscoveryStarted("_modi._udp."); start.await()
        api.events.onServiceFound(service("same", 1)); api.events.onServiceFound(service("other", 2))
        assertEquals(1, api.resolves.size)
        val stop = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }
        assertEquals(1, api.stops); assertFalse(stop.isCompleted)
        api.events.onDiscoveryStopped("_modi._udp."); assertFalse(stop.isCompleted)
        api.resolves[0].second.onServiceResolved(service("same", 1234))
        stop.await(); assertEquals(LanDiscoveryState.Closed, discovery.state); assertTrue(discovery.discover().isEmpty())
        api.events.onServiceFound(service("late", 3)); assertEquals(1, api.resolves.size)
        discovery.close(); assertEquals(1, api.stops)
    }
    @Test fun lostTargetAndSameNameRediscoveryCannotBeResurrectedByOldResolve(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        api.events.onServiceFound(service("one", 1)); api.events.onServiceLost(service("one", 1)); api.events.onServiceFound(service("one", 2))
        api.resolves[0].second.onServiceResolved(service("one", 1111)); assertTrue(discovery.discover().isEmpty())
        assertEquals(2, api.resolves.size); api.resolves[1].second.onServiceResolved(service("one", 2222))
        assertEquals("udp://127.0.0.1:2222", discovery.discover().single().endpoint.value)
        val stop = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }; api.events.onDiscoveryStopped("_modi._udp."); stop.await()
    }
    @Test fun stoppingWhileNativeStartPendingDoesNotReleaseEarlyOrStartQueuedResolve(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { runCatching { discovery.start() } }
        val stop = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }
        assertEquals(0, api.stops); assertFalse(stop.isCompleted)
        api.events.onDiscoveryStarted("_modi._udp."); assertEquals(1, api.stops)
        api.events.onServiceFound(service("late", 1)); assertTrue(api.resolves.isEmpty())
        api.events.onDiscoveryStopped("_modi._udp."); stop.await(); assertTrue(start.await().isFailure)
    }
    @Test fun failedNativeStopIsQuarantinedRatherThanReportedClosed(): Unit = runBlocking {
        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        val stop = async(start = CoroutineStart.UNDISPATCHED) { runCatching { discovery.close() } }
        api.events.onStopDiscoveryFailed("_modi._udp.", 0)
        assertTrue(stop.await().isFailure); assertEquals(LanDiscoveryState.ReleaseFailed, discovery.state)
        assertTrue(runCatching { discovery.start() }.isFailure)
    }
    @Test fun onDemandDiscoveryDefersNativeResolveUntilDiscoverIsRequestedAndClosesUnusedCleanly(): Unit = runBlocking {
        val unusedApi = FakeNsd(); val unused = AndroidLanDiscovery(unusedApi, resolveOnDemand = true)
        val unusedStart = async(start = CoroutineStart.UNDISPATCHED) { unused.start() }; unusedApi.events.onDiscoveryStarted("_modi._udp."); unusedStart.await()
        unusedApi.events.onServiceFound(service("departing", 1))
        assertTrue(unusedApi.resolves.isEmpty())
        val unusedStop = async(start = CoroutineStart.UNDISPATCHED) { unused.close() }; unusedApi.events.onDiscoveryStopped("_modi._udp."); unusedStop.await()
        assertEquals(LanDiscoveryState.Closed, unused.state); assertTrue(unusedApi.resolves.isEmpty())

        val api = FakeNsd(); val discovery = AndroidLanDiscovery(api, resolveOnDemand = true)
        val start = async(start = CoroutineStart.UNDISPATCHED) { discovery.start() }; api.events.onDiscoveryStarted("_modi._udp."); start.await()
        api.events.onServiceFound(service("active-peer", 1))
        assertTrue(api.resolves.isEmpty())
        assertTrue(discovery.discover().isEmpty())
        assertEquals(1, api.resolves.size)
        api.resolves.single().second.onServiceResolved(service("active-peer", 51485).apply { serviceType = "._modi._udp" })
        assertEquals("udp://127.0.0.1:51485", discovery.discover().single().endpoint.value)
        val stop = async(start = CoroutineStart.UNDISPATCHED) { discovery.close() }; api.events.onDiscoveryStopped("_modi._udp."); stop.await()
        assertEquals(LanDiscoveryState.Closed, discovery.state)
    }
    @Test fun actualAndroidNsdStartAndStopDoesNotCreateBusinessConnections(): Unit = runBlocking {
        // Real framework calls. Does not require/enable Internet or prove another device was discovered.
        val discovery = AndroidLanDiscovery(InstrumentationRegistry.getInstrumentation().targetContext)
        try { withTimeout(10000) { discovery.start() }; assertEquals(LanDiscoveryState.Active, discovery.state) }
        finally { withTimeout(10000) { discovery.close() } }
        assertEquals(LanDiscoveryState.Closed, discovery.state); assertTrue(discovery.discover().isEmpty())
    }
    private fun service(name: String, portNumber: Int) = NsdServiceInfo().apply {
        serviceName = name; serviceType = "_modi._udp."; port = portNumber; host = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
    }
    private class FakeNsd : ILanNsdOperations {
        lateinit var events: NsdManager.DiscoveryListener
        var starts = 0; var stops = 0
        val resolves = mutableListOf<Pair<NsdServiceInfo, NsdManager.ResolveListener>>()
        override fun discover(events: NsdManager.DiscoveryListener) { this.events = events; starts++ }
        override fun stop(events: NsdManager.DiscoveryListener) { assertSame(this.events, events); stops++ }
        override fun resolve(service: NsdServiceInfo, result: NsdManager.ResolveListener) { resolves.add(service to result) }
    }
    private class FakeRegistration : ILanNsdRegistrationOperations {
        lateinit var events: NsdManager.RegistrationListener
        var unregistrations = 0
        override fun register(service: NsdServiceInfo, events: NsdManager.RegistrationListener) { this.events = events }
        override fun unregister(events: NsdManager.RegistrationListener) { assertSame(this.events, events); unregistrations++ }
    }
}
