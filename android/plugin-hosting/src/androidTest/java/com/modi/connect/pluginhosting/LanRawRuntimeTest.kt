package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.OwnedResourceScope
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.transports.lan.LanUdpConnector
import com.modi.connect.transports.lan.LanTransportPlugin
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.runtime.HostPluginDefinition
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.channels.Channel
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.net.*

/** Actual Android UDP sockets, confined to device loopback. Not cross-device LAN or authenticated protocol. */
@RunWith(AndroidJUnit4::class)
class LanRawRuntimeTest {
    @Test fun passiveListenerSourcesStayIndependentAndPluginOwnsBoundSocketOnART(): Unit = runBlocking {
        val plugin = LanTransportPlugin("127.0.0.1", 0); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(LanTransportPlugin.declaration, { plugin })); host.initialize()
        val port = plugin.listeningPort!!; val admitted = Channel<ITransportConnection>(4)
        val collector = launch { plugin.accept().collect { admitted.send(it) } }
        try {
            DatagramSocket().use { a -> DatagramSocket().use { b ->
                val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)); a.connect(loopback, port); b.connect(loopback, port); b.soTimeout = 5000
                a.send(DatagramPacket(byteArrayOf(1), 1)); val one = withTimeout(5000) { admitted.receive() }
                b.send(DatagramPacket(byteArrayOf(2), 1)); val two = withTimeout(5000) { admitted.receive() }
                assertNotEquals(one.id, two.id); assertArrayEquals(byteArrayOf(1), one.receive().first()); assertArrayEquals(byteArrayOf(2), two.receive().first())
                one.close(); assertEquals(TransportConnectionState.Connected, two.state); two.send(byteArrayOf(3)); assertArrayEquals(byteArrayOf(3), receive(b).first)
                b.send(DatagramPacket(byteArrayOf(4), 1)); assertArrayEquals(byteArrayOf(4), withTimeout(5000) { two.receive().first() })
                host.shutdown(); assertEquals(TransportConnectionState.Closed, two.state)
            } }
            DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port)).close()
        } finally { host.shutdown(); collector.cancelAndJoin() }
    }
    @Test fun transportPluginHostOwnsRealSocketAndRejectsHotUnloadOnART(): Unit = runBlocking {
        server().use { server ->
            val plugin = LanTransportPlugin(); val host = PluginRuntimeHost(emptyList())
            host.registerExternal(HostPluginDefinition(LanTransportPlugin.declaration, { plugin }))
            try {
                host.initialize(); val wire = plugin.connect(request(server))
                assertTrue(runCatching { host.deactivateExternal(LanTransportPlugin.declaration.id) }.isFailure)
                assertEquals(TransportConnectionState.Connected, wire.state)
                wire.send(byteArrayOf(1, 2)); val (data, address) = receive(server); assertArrayEquals(byteArrayOf(1, 2), data)
                server.send(DatagramPacket(byteArrayOf(3), 1, address)); assertArrayEquals(byteArrayOf(3), withTimeout(5000) { wire.receive().first() })
                host.shutdown(); assertEquals(TransportConnectionState.Closed, wire.state); DatagramSocket(address).close()
                assertTrue(runCatching { plugin.connect(request(server)) }.isFailure)
            } finally { host.shutdown() }
        }
    }
    @Test fun sharedPhysicalSocketSurvivesOneUsageReleaseOnART(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector().connect(request(server)); val firstScope = OwnedResourceScope(); val secondScope = OwnedResourceScope()
            try {
                val peer = PeerId.parse("fixture.remote"); val sessions = SessionRegistry(PeerId.parse("fixture.local")); val session = sessions.open(peer, PluginInstanceId.new())
                val owner = ConnectionLeasePool(sessions).register(peer, wire)
                fun business() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
                owner.acquire(firstScope, session, PluginInstanceId.new(), business(), CapabilityId.parse("audio"))
                owner.acquire(secondScope, session, PluginInstanceId.new(), business(), CapabilityId.parse("file"))
                firstScope.stop(); assertEquals(TransportConnectionState.Connected, wire.state); assertEquals(1, session.getSnapshot().connections.size)
                wire.send(byteArrayOf(6)); val address = receive(server).second
                server.send(DatagramPacket(byteArrayOf(7), 1, address)); assertArrayEquals(byteArrayOf(7), withTimeout(5000) { wire.receive().first() })
                secondScope.stop(); assertEquals(TransportConnectionState.Closed, wire.state); assertTrue(session.getSnapshot().connections.isEmpty())
                DatagramSocket(address).close()
            } finally { firstScope.stop(); secondScope.stop(); wire.close() }
        }
    }
    private fun server() = DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), 0)).also { it.soTimeout = 5000 }
    private fun request(server: DatagramSocket) = TransportConnectRequest(PeerId.parse("fixture.remote"),
        TransportEndpoint.parse("udp://127.0.0.1:${server.localPort}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
    private fun receive(server: DatagramSocket): Pair<ByteArray, SocketAddress> {
        val packet = DatagramPacket(ByteArray(2048), 2048); server.receive(packet); return packet.data.copyOf(packet.length) to packet.socketAddress
    }
    @Test fun independentSocketsAndScopedLeasesCloseOnlyTheirOwnConnectionOnART(): Unit = runBlocking {
        server().use { server ->
            val connector = LanUdpConnector(); val a = connector.connect(request(server)); val b = connector.connect(request(server))
            val firstScope = OwnedResourceScope(); val secondScope = OwnedResourceScope()
            try {
                val peer = PeerId.parse("fixture.remote"); val sessions = SessionRegistry(PeerId.parse("fixture.local")); val pool = ConnectionLeasePool(sessions)
                val first = sessions.open(peer, PluginInstanceId.new()); val second = sessions.open(peer, PluginInstanceId.new())
                fun business() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
                pool.register(peer, a).acquire(firstScope, first, PluginInstanceId.new(), business(), CapabilityId.parse("audio"))
                pool.register(peer, b).acquire(secondScope, second, PluginInstanceId.new(), business(), CapabilityId.parse("file"))
                a.send(byteArrayOf(1)); val one = receive(server); b.send(byteArrayOf(2)); val two = receive(server); assertNotEquals(one.second, two.second)
                firstScope.stop(); assertEquals(TransportConnectionState.Closed, a.state); assertTrue(first.getSnapshot().connections.isEmpty())
                DatagramSocket(one.second).close(); assertEquals(TransportConnectionState.Connected, b.state)
                b.send(byteArrayOf(3)); assertArrayEquals(byteArrayOf(3), receive(server).first)
                val reply = byteArrayOf(9, 8); server.send(DatagramPacket(reply, reply.size, two.second))
                assertArrayEquals(reply, withTimeout(5000) { b.receive().first() })
                secondScope.stop(); assertEquals(TransportConnectionState.Closed, b.state); assertTrue(second.getSnapshot().connections.isEmpty())
            } finally { firstScope.stop(); secondScope.stop(); a.close(); b.close() }
        }
    }
    @Test fun cancellingReadLeavesSocketAvailableForANewReaderOnART(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector().connect(request(server))
            try {
                val pending = async(start = CoroutineStart.UNDISPATCHED) { wire.receive().first() }; pending.cancelAndJoin()
                assertEquals(TransportConnectionState.Connected, wire.state); wire.send(byteArrayOf(1)); val address = receive(server).second
                val reply = byteArrayOf(4); server.send(DatagramPacket(reply, reply.size, address))
                assertArrayEquals(reply, withTimeout(5000) { wire.receive().first() })
            } finally { wire.close() }
        }
    }
}
