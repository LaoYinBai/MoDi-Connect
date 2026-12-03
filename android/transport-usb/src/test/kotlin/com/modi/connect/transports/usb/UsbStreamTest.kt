package com.modi.connect.transports.usb

import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test
import java.net.*
import java.io.ByteArrayOutputStream

class UsbStreamTest {
    private fun client(port: Int) = Socket(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port).apply { soTimeout = 5000 }
    @Test fun `bytes have no packet framing and buffers remain owned`(): Unit = runBlocking {
        val listener = UsbLoopbackListener(0)
        try { client(listener.port).use { remote ->
            val wire = withTimeout(5000) { listener.accept().first() }
            val bytes = ByteArray(40000) { (it % 251).toByte() }
            val reading = async { withTimeout(5000) {
                val output = ByteArrayOutputStream()
                wire.receive().takeWhile { output.write(it); output.size() < bytes.size }.collect()
                output.toByteArray()
            } }
            withContext(Dispatchers.IO) { remote.getOutputStream().write(bytes, 0, 7); remote.getOutputStream().write(bytes, 7, bytes.size - 7) }
            assertArrayEquals(bytes, reading.await())
            assertEquals(TransportDeliveryMode.ByteStream, wire.descriptor.deliveryMode)
            assertEquals(3, wire.send(byteArrayOf(9, 8, 7)).bytesTransferred)
            assertArrayEquals(byteArrayOf(9, 8, 7), withContext(Dispatchers.IO) { remote.getInputStream().readNBytes(3) })
            wire.close(); assertEquals(TransportConnectionState.Closed, wire.state)
        } } finally { listener.close() }
    }
    @Test fun `closing one stream never closes another and root shutdown frees the port`(): Unit = runBlocking {
        val listener = UsbLoopbackListener(0); val port = listener.port
        try { client(port).use { a -> client(port).use { b ->
            val first = withTimeout(5000) { listener.accept().first() }; val second = withTimeout(5000) { listener.accept().first() }
            first.close(); assertEquals(TransportConnectionState.Connected, second.state)
            second.send(byteArrayOf(4)); assertEquals(4, withContext(Dispatchers.IO) { b.getInputStream().read() })
            listener.close(); assertEquals(TransportConnectionState.Closed, second.state)
            assertEquals(-1, withContext(Dispatchers.IO) { a.getInputStream().read() })
        } } } finally { listener.close() }
        ServerSocket(port, 1, InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))).close()
    }
    @Test fun `cancelled reader can be replaced without closing the stream`(): Unit = runBlocking {
        val listener = UsbLoopbackListener(0)
        try { client(listener.port).use { remote ->
            val wire = withTimeout(5000) { listener.accept().first() }
            val reader = launch(start = CoroutineStart.UNDISPATCHED) { wire.receive().collect() }; reader.cancelAndJoin()
            assertEquals(TransportConnectionState.Connected, wire.state)
            remote.getOutputStream().write(5); assertArrayEquals(byteArrayOf(5), withTimeout(5000) { wire.receive().first() })
        } } finally { listener.close() }
    }
    @Test fun `EOF completes receive and closes owned socket`(): Unit = runBlocking {
        val listener = UsbLoopbackListener(0)
        try {
            val remote = client(listener.port); val wire = withTimeout(5000) { listener.accept().first() }; remote.close()
            withTimeout(5000) { wire.receive().collect() }; wire.close(); assertEquals(TransportConnectionState.Closed, wire.state)
        } finally { listener.close() }
    }
    @Test fun `shutdown interrupts blocked accept and receive without remote cooperation`(): Unit = runBlocking {
        val listener = UsbLoopbackListener(0)
        try { client(listener.port).use {
            val wire = withTimeout(5000) { listener.accept().first() }; val read = launch { wire.receive().collect() }
            val accept = launch { listener.accept().collect() }
            withTimeout(5000) { listener.close(); read.join(); accept.join() }; assertEquals(TransportConnectionState.Closed, wire.state)
        } } finally { listener.close() }
    }
    @Test fun `host owns listener and transport refuses hot unload and reopening`(): Unit = runBlocking {
        val plugin = UsbTransportPlugin(0); assertNull(plugin.listeningPort); val host = PluginRuntimeHost(emptyList())
        assertTrue(runCatching { plugin.prepareLocalEndpoints() }.isFailure)
        host.registerExternal(HostPluginDefinition(UsbTransportPlugin.declaration, { plugin })); host.initialize()
        try {
            val port = checkNotNull(plugin.listeningPort)
            assertTrue(port > 0)
            assertEquals("usb://loopback/tcp/$port", plugin.prepareLocalEndpoints().single().value)
            assertTrue(runCatching { host.deactivateExternal(UsbTransportPlugin.declaration.id) }.isFailure)
            client(port).use {
                val wire = withTimeout(5000) { plugin.accept().first() }; host.shutdown(); assertEquals(TransportConnectionState.Closed, wire.state)
            }
            assertTrue(runCatching { plugin.prepareLocalEndpoints() }.isFailure)
            assertTrue(runCatching { plugin.accept().first() }.isFailure)
        } finally { host.shutdown() }
    }
}
