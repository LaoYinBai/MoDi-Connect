package com.modi.connect.transports.p2p

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.lan.LanUdpConnector
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test
import java.net.*

class LanP2pIsolationTest {
    @Test fun `LAN receive failure and close keep P2P working`() = exercise(true)
    @Test fun `P2P receive failure and close keep LAN working`() = exercise(false)
    private fun exercise(failLan: Boolean): Unit = runBlocking {
        DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), 0)).use { server ->
            server.soTimeout = 5000
            val request = TransportConnectRequest(PeerId.parse("fixture.remote"), TransportEndpoint.parse("udp://127.0.0.1:${server.localPort}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
            val lan = LanUdpConnector(16).connect(request); val p2p = P2pUdpConnector(16).connect(request)
            try {
                val addresses = listOf(lan, p2p).associateWith { connection -> connection.send(byteArrayOf(1)); receive(server).second }
                assertNotEquals(addresses[lan], addresses[p2p]); val failed = if (failLan) lan else p2p; val healthy = if (failLan) p2p else lan
                server.send(DatagramPacket(ByteArray(17), 17, addresses.getValue(failed)))
                assertTrue(runCatching { withTimeout(5000) { failed.receive().first() } }.isFailure)
                assertEquals(TransportConnectionState.Failed, failed.state); failed.close(); assertEquals(TransportConnectionState.Connected, healthy.state)
                healthy.send(byteArrayOf(2)); val received = receive(server); assertArrayEquals(byteArrayOf(2), received.first)
                server.send(DatagramPacket(byteArrayOf(3), 1, received.second)); assertArrayEquals(byteArrayOf(3), withTimeout(5000) { healthy.receive().first() })
            } finally { lan.close(); p2p.close() }
        }
    }
    private fun receive(server: DatagramSocket): Pair<ByteArray, SocketAddress> {
        val packet = DatagramPacket(ByteArray(32), 32); server.receive(packet); return packet.data.copyOf(packet.length) to packet.socketAddress
    }
}
