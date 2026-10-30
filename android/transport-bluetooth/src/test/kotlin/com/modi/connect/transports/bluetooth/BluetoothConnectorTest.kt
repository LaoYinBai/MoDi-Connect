package com.modi.connect.transports.bluetooth

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.*
import java.util.concurrent.CountDownLatch
import com.modi.connect.runtime.*

class BluetoothConnectorTest {
    @Test fun `root shutdown closes owned streams while child close preserves another`(): Unit = runBlocking {
        java.net.ServerSocket(0, 2, java.net.InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))).use { server ->
            val plugin = BluetoothTransportPlugin(BluetoothConnector { _, _ ->
                val socket = java.net.Socket(java.net.InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), server.localPort)
                object : IBluetoothSocket {
                    override val input get() = socket.getInputStream()
                    override val output get() = socket.getOutputStream()
                    override fun connect() { }
                    override fun close() = socket.close()
                }
            })
            val host = PluginRuntimeHost(emptyList()); host.registerExternal(HostPluginDefinition(BluetoothTransportPlugin.declaration, { plugin })); host.initialize()
            try {
                val target = request("rfcomm://AA:BB:CC:DD:EE:FF/3a608b9b-fc75-4f34-9f25-581d27118fe5")
                val first = plugin.connect(target); val second = plugin.connect(target)
                server.accept().use { serverOne -> server.accept().use { serverTwo ->
                    serverOne.soTimeout = 3000; serverTwo.soTimeout = 3000
                    first.close(); assertEquals(TransportConnectionState.Connected, second.state)
                    second.send(byteArrayOf(6)); assertEquals(6, serverTwo.getInputStream().read())
                    withTimeout(3000) { host.shutdown() }; assertEquals(TransportConnectionState.Closed, second.state)
                    assertEquals(-1, serverOne.getInputStream().read())
                } }
            } finally { host.shutdown() }
        }
    }
    @Test fun `plugin stop cancels and joins pending creation and forbids hot unload`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val release = CountDownLatch(1); var completed = false; var calls = 0
        val plugin = BluetoothTransportPlugin(BluetoothConnector { _, _ -> calls++; object : IBluetoothSocket {
            override val input: InputStream get() = error("Not connected")
            override val output: OutputStream get() = error("Not connected")
            override fun connect() { entered.complete(Unit); release.await(); completed = true; throw IOException("Closed") }
            override fun close() { release.countDown() }
        } })
        val host = PluginRuntimeHost(emptyList()); host.registerExternal(HostPluginDefinition(BluetoothTransportPlugin.declaration, { plugin })); host.initialize()
        assertEquals(0, calls); assertTrue(runCatching { host.deactivateExternal(BluetoothTransportPlugin.declaration.id) }.isFailure)
        val creating = async { runCatching { plugin.connect(request("rfcomm://AA:BB:CC:DD:EE:FF/3a608b9b-fc75-4f34-9f25-581d27118fe5")) } }
        withTimeout(3000) { entered.await(); host.shutdown(); assertTrue(creating.await().isFailure) }
        assertTrue(completed); assertTrue(runCatching { plugin.connect(request("rfcomm://AA:BB:CC:DD:EE:FF/3a608b9b-fc75-4f34-9f25-581d27118fe5")) }.isFailure)
        assertEquals(1, calls)
    }
    private fun request(endpoint: String) = TransportConnectRequest(PeerId.parse("fixture.pc"), TransportEndpoint.parse(endpoint), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
    @Test fun `invalid target never asks platform to select a computer`(): Unit = runBlocking {
        var calls = 0; val connector = BluetoothConnector { _, _ -> calls++; error("Must not create socket") }
        assertTrue(runCatching { connector.connect(request("rfcomm://first-computer/service")) }.isFailure); assertEquals(0, calls)
    }
    @Test fun `cancel interrupts blocking connect and joins its native operation`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val close = CountDownLatch(1); var completed = false
        val connector = BluetoothConnector { _, _ -> object : IBluetoothSocket {
            override val input: InputStream get() = error("Not connected")
            override val output: OutputStream get() = error("Not connected")
            override fun connect() { entered.complete(Unit); close.await(); completed = true; throw IOException("Closed") }
            override fun close() { close.countDown() }
        } }
        val creating = launch { connector.connect(request("rfcomm://AA:BB:CC:DD:EE:FF/3a608b9b-fc75-4f34-9f25-581d27118fe5")) }
        withTimeout(3000) { entered.await(); creating.cancelAndJoin() }; assertTrue(completed)
    }
}
