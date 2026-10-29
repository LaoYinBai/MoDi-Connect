package com.modi.connect.transports.p2p

import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.collect
import org.junit.Assert.*
import org.junit.Test
import java.net.*
import java.io.IOException

class P2pUdpListenerTest {
    private fun sender(port: Int) = DatagramSocket().also { it.connect(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port); it.soTimeout = 5000 }
    private fun send(socket: DatagramSocket, bytes: ByteArray) = socket.send(DatagramPacket(bytes, bytes.size))
    private fun receive(socket: DatagramSocket): ByteArray { val packet = DatagramPacket(ByteArray(64), 64); socket.receive(packet); return packet.data.copyOf(packet.length) }
    @Test fun `passive listener sources independent and child close keeps others alive`(): Unit = runBlocking {
        val listener = P2pUdpListener("127.0.0.1", 0); val accepted = Channel<ITransportConnection>(4); val collector = launch { listener.accept().collect { accepted.send(it) } }
        try {
            sender(listener.port).use { a -> sender(listener.port).use { b ->
                send(a, byteArrayOf(1)); val first = withTimeout(5000) { accepted.receive() }
                send(b, byteArrayOf(2)); val second = withTimeout(5000) { accepted.receive() }; assertNotEquals(first.id, second.id)
                assertArrayEquals(byteArrayOf(1), withTimeout(5000) { first.receive().first() }); assertArrayEquals(byteArrayOf(2), second.receive().first())
                first.close(); assertEquals(TransportConnectionState.Closed, first.state); assertEquals(TransportConnectionState.Connected, second.state)
                second.send(byteArrayOf(3)); assertArrayEquals(byteArrayOf(3), receive(b)); send(b, byteArrayOf(4)); assertArrayEquals(byteArrayOf(4), withTimeout(5000) { second.receive().first() })
            } }
        } finally { listener.close(); collector.cancelAndJoin() }
    }
    @Test fun `oversize fails known source only and unknown oversize never admitted`(): Unit = runBlocking {
        val listener = P2pUdpListener("127.0.0.1", 0, 16, 4); val accepted = Channel<ITransportConnection>(4); val collector = launch { listener.accept().collect { accepted.send(it) } }
        try {
            sender(listener.port).use { a -> sender(listener.port).use { b ->
                send(a, byteArrayOf(1)); val first = withTimeout(5000) { accepted.receive() }; first.receive().first()
                send(a, ByteArray(17)); assertTrue(runCatching { withTimeout(5000) { first.receive().first() } }.exceptionOrNull() is IOException)
                send(b, ByteArray(17)); send(b, byteArrayOf(2)); val second = withTimeout(5000) { accepted.receive() }
                assertArrayEquals(byteArrayOf(2), second.receive().first()); first.close(); second.close()
            } }
        } finally { listener.close(); collector.cancelAndJoin() }
    }
    @Test fun `listener close joins children and releases native port`(): Unit = runBlocking {
        val listener = P2pUdpListener("127.0.0.1", 0); val port = listener.port; val accepted = Channel<ITransportConnection>(1)
        val collector = launch { listener.accept().collect { accepted.send(it) } }
        sender(port).use { send(it, byteArrayOf(1)) }; val wire = withTimeout(5000) { accepted.receive() }
        listener.close(); listener.close(); assertEquals(port, listener.port); assertEquals(TransportConnectionState.Closed, wire.state); withTimeout(5000) { collector.join() }
        DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port)).close()
    }
}
