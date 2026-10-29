package com.modi.connect.transports.lan

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.net.*
import kotlin.coroutines.CoroutineContext
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

class LanUdpConnectorTest {
    @Test fun `endpoint validation matches shared vectors without network effects`() {
        val root = generateSequence(java.io.File(System.getProperty("user.dir"))) { it.parentFile }.first { java.io.File(it, "version.json").isFile }
        java.io.File(root, "scripts/architecture/nextcore2-lan-endpoints.tsv").readLines().filter { !it.startsWith('#') && it.isNotEmpty() }.forEach { line ->
            val fields = line.split('\t'); if (fields[2].toBooleanStrict()) assertTrue(LanEndpoint.parse(fields[1]).port in 1..65535)
            else assertThrows(fields[0], IllegalArgumentException::class.java) { LanEndpoint.parse(fields[1]) }
        }
    }
    @Test fun `cancellation before created connection reaches caller closes the undelivered socket`(): Unit = runBlocking {
        server().use { server ->
            val dispatcher = QueuedDispatcher(); val owner = SupervisorJob(); val socket = AtomicReference<DatagramSocket>()
            val connector = LanUdpConnector(1200, 64) { DatagramSocket().also(socket::set) }
            val task = CoroutineScope(owner + dispatcher).async { connector.connect(request(server)) }
            try {
                dispatcher.next().run() // Enter the caller; creation runs on the I/O dispatcher.
                val delivery = dispatcher.next() // I/O has produced the result, but caller has not received it.
                task.cancel(); delivery.run()
                val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(5)
                while (!task.isCompleted && System.nanoTime() < deadline) dispatcher.queue.poll(100, TimeUnit.MILLISECONDS)?.run()
                assertTrue(task.isCompleted); assertTrue(task.isCancelled); assertNotNull(socket.get()); assertTrue("Undelivered socket leaked", socket.get().isClosed)
            } finally { owner.cancel(); socket.get()?.close() }
        }
    }
    private class QueuedDispatcher : CoroutineDispatcher() {
        val queue = LinkedBlockingQueue<Runnable>()
        override fun dispatch(context: CoroutineContext, block: Runnable) { queue.add(block) }
        fun next(): Runnable = queue.poll(5, TimeUnit.SECONDS) ?: error("Expected controlled dispatch did not arrive")
    }
    private fun server() = DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), 0)).also { it.soTimeout = 5000 }
    private fun request(server: DatagramSocket) = TransportConnectRequest(PeerId.parse("fixture.remote"), TransportEndpoint.parse("udp://127.0.0.1:${server.localPort}"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
    private fun receive(server: DatagramSocket): Pair<ByteArray, SocketAddress> {
        val packet = DatagramPacket(ByteArray(2048), 2048); server.receive(packet); return packet.data.copyOf(packet.length) to packet.socketAddress
    }
    private fun send(server: DatagramSocket, data: ByteArray, target: SocketAddress) = server.send(DatagramPacket(data, data.size, target))

    @Test fun `actual datagrams preserve boundaries and owned receive bytes`(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector().connect(request(server))
            try {
                assertEquals(TransportConnectionState.Connected, wire.state); assertEquals(3, wire.send(byteArrayOf(1, 2, 3)).bytesTransferred)
                val (bytes, address) = receive(server); assertArrayEquals(byteArrayOf(1, 2, 3), bytes)
                send(server, byteArrayOf(4, 5), address); val first = withTimeout(5000) { wire.receive().first() }
                send(server, byteArrayOf(6), address); val second = withTimeout(5000) { wire.receive().first() }
                assertArrayEquals(byteArrayOf(4, 5), first); assertArrayEquals(byteArrayOf(6), second)
            } finally { wire.close() }
        }
    }
    @Test fun `two connections duplex and closing one releases only its socket`(): Unit = runBlocking {
        server().use { server ->
            val connector = LanUdpConnector(); val a = connector.connect(request(server)); val b = connector.connect(request(server))
            try {
                a.send(byteArrayOf(1)); val one = receive(server).second; b.send(byteArrayOf(2)); val two = receive(server).second; assertNotEquals(one, two)
                a.close(); assertEquals(TransportConnectionState.Closed, a.state); DatagramSocket(one).close()
                assertEquals(TransportConnectionState.Connected, b.state); b.send(byteArrayOf(3)); assertArrayEquals(byteArrayOf(3), receive(server).first)
                send(server, byteArrayOf(9), two); assertArrayEquals(byteArrayOf(9), withTimeout(5000) { b.receive().first() })
            } finally { a.close(); b.close() }
        }
    }
    @Test fun `close ends pending receiver and is idempotent`(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector().connect(request(server)); val incoming = async { runCatching { wire.receive().first() } }
            coroutineScope { listOf(async { wire.close() }, async { wire.close() }).awaitAll() }
            assertTrue(withTimeout(5000) { incoming.await() }.isFailure); assertEquals(TransportConnectionState.Closed, wire.state)
            expectFailure<IllegalStateException> { wire.send(byteArrayOf(1)) }
        }
    }
    @Test fun `cancelling reader does not close physical connection`(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector().connect(request(server))
            try {
                val first = async(start = CoroutineStart.UNDISPATCHED) { wire.receive().first() }; first.cancelAndJoin()
                assertEquals(TransportConnectionState.Connected, wire.state); wire.send(byteArrayOf(1)); val address = receive(server).second
                send(server, byteArrayOf(7), address); assertArrayEquals(byteArrayOf(7), withTimeout(5000) { wire.receive().first() })
            } finally { wire.close() }
        }
    }
    @Test fun `oversized send rejected without poisoning valid operations`(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector(16, 4).connect(request(server))
            try { expectFailure<IllegalArgumentException> { wire.send(ByteArray(17)) }; wire.send(byteArrayOf(1)); assertEquals(1, receive(server).first.size) }
            finally { wire.close() }
        }
    }
    @Test fun `oversized receive fails one connection and keeps another alive`(): Unit = runBlocking {
        server().use { server ->
            val connector = LanUdpConnector(16, 4); val a = connector.connect(request(server)); val b = connector.connect(request(server))
            try {
                a.send(byteArrayOf(1)); val address = receive(server).second; send(server, ByteArray(17), address)
                expectFailure<IOException> { withTimeout(5000) { a.receive().first() } }
                assertEquals(TransportConnectionState.Failed, a.state); assertEquals(TransportConnectionState.Connected, b.state)
                b.send(byteArrayOf(8)); assertArrayEquals(byteArrayOf(8), receive(server).first)
            } finally { a.close(); b.close() }
        }
    }
    @Test fun `slow reader overflow is observable`(): Unit = runBlocking {
        server().use { server ->
            val wire = LanUdpConnector(16, 1).connect(request(server))
            try {
                wire.send(byteArrayOf(1)); val address = receive(server).second; send(server, byteArrayOf(2), address); send(server, byteArrayOf(3), address)
                withTimeout(5000) { while (wire.state == TransportConnectionState.Connected) delay(1) }
                assertEquals(TransportConnectionState.Failed, wire.state); assertArrayEquals(byteArrayOf(2), wire.receive().first())
                expectFailure<IOException> { wire.receive().first() }
            } finally { wire.close() }
        }
    }
    @Test fun `invalid endpoint never falls back to a different target`(): Unit = runBlocking {
        for (endpoint in listOf("tcp://127.0.0.1:1234", "udp://example.invalid:1234", "udp://127.0.0.1:1234/path", "udp://user@127.0.0.1:1234")) {
            val request = TransportConnectRequest(PeerId.parse("fixture.remote"), TransportEndpoint.parse(endpoint), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
            expectFailure<IllegalArgumentException> { LanUdpConnector().connect(request) }
        }
    }
    private suspend inline fun <reified T : Throwable> expectFailure(block: suspend () -> Unit) {
        try { block() } catch (error: Throwable) { if (error is T) return else throw error }; fail("Expected ${T::class.java.simpleName}")
    }
}
