package com.modi.connect.transports.p2p

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.net.*
import kotlinx.coroutines.flow.first

class P2pTransportPluginTest {
    @Test fun `explicit passive listener and accepted connection close with plugin lifetime`(): Unit = runBlocking {
        val plugin = P2pTransportPlugin("127.0.0.1", 0); val host = start(plugin); val port = plugin.listeningPort!!
        DatagramSocket().use { sender ->
            sender.connect(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port); sender.send(DatagramPacket(byteArrayOf(1), 1))
            val connection = withTimeout(5000) { plugin.accept().first() }; host.shutdown(); assertEquals(TransportConnectionState.Closed, connection.state)
        }
        DatagramSocket(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), port)).close()
    }
    @Test fun `pending creation cannot delay cleanup of existing connections`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); var calls = 0
        val factory = Factory(creating = { calls++; if (calls == 2) { entered.complete(Unit); finish.await() } })
        val plugin = P2pTransportPlugin(factory, factory); val host = start(plugin); plugin.connect(request()); val existing = factory.created[0]
        val creating = async { runCatching { plugin.connect(request()) } }; withTimeout(5000) { entered.await() }
        val stopping = async(start = CoroutineStart.UNDISPATCHED) { plugin.release() }
        try { withTimeout(2000) { while (existing.closes == 0) delay(1) }; assertFalse(stopping.isCompleted) }
        finally { finish.complete(Unit); creating.await(); stopping.await(); host.shutdown() }
    }
    private fun request() = TransportConnectRequest(PeerId.parse("fixture.remote"), TransportEndpoint.parse("udp://127.0.0.1:1234"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
    private suspend fun start(plugin: P2pTransportPlugin): PluginRuntimeHost {
        val host = PluginRuntimeHost(emptyList()); host.registerExternal(HostPluginDefinition(P2pTransportPlugin.declaration, { plugin })); host.initialize(); return host
    }
    @Test fun `startup never connects and transport hot unload is refused`(): Unit = runBlocking {
        val factory = Factory(); val plugin = P2pTransportPlugin(factory, factory)
        assertTrue(runCatching { plugin.connect(request()) }.exceptionOrNull() is IllegalStateException)
        val host = start(plugin); assertEquals(0, factory.calls); assertFalse(host.snapshots.single().protectedCore)
        val wire = plugin.connect(request()); assertTrue(runCatching { host.deactivateExternal(P2pTransportPlugin.declaration.id) }.isFailure)
        assertEquals(TransportConnectionState.Connected, wire.state); host.shutdown(); assertEquals(TransportConnectionState.Closed, wire.state)
        assertEquals(1, factory.created.single().closes); assertTrue(runCatching { plugin.connect(request()) }.isFailure)
    }
    @Test fun `closing a child reclaims only its own budget`(): Unit = runBlocking {
        val factory = Factory(); val plugin = P2pTransportPlugin(factory, factory, 2); val host = start(plugin)
        val a = plugin.connect(request()); val b = plugin.connect(request()); assertTrue(runCatching { plugin.connect(request()) }.isFailure); assertEquals(2, factory.calls)
        a.close(); val c = plugin.connect(request()); assertEquals(TransportConnectionState.Connected, b.state); assertEquals(3, factory.calls)
        host.shutdown(); assertEquals(TransportConnectionState.Closed, b.state); assertEquals(TransportConnectionState.Closed, c.state)
        assertTrue(factory.created.all { it.closes == 1 })
    }
    @Test fun `shutdown waits pending creation and disposes late result`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        val factory = Factory(creating = { entered.complete(Unit); finish.await() }); val plugin = P2pTransportPlugin(factory, factory); val host = start(plugin)
        val creating = async { runCatching { plugin.connect(request()) } }; withTimeout(5000) { entered.await() }
        val stopping = async(start = CoroutineStart.UNDISPATCHED) { plugin.release() }
        try { assertFalse(stopping.isCompleted) } finally { finish.complete(Unit) }
        assertTrue(creating.await().isFailure); stopping.await(); assertEquals(1, factory.created.single().closes); assertEquals(0, plugin.ownedConnectionCount); host.shutdown()
    }
    @Test fun `failed child cleanup stays owned and prevents successful module release`(): Unit = runBlocking {
        val factory = Factory(failClose = true); val plugin = P2pTransportPlugin(factory, factory); val host = start(plugin); val wire = plugin.connect(request())
        assertTrue(runCatching { wire.close() }.exceptionOrNull() is IOException); assertEquals(1, plugin.ownedConnectionCount)
        assertTrue(runCatching { host.shutdown() }.isFailure); assertEquals(PluginRuntimeState.ReleaseFailed, host.snapshots.single().state)
        assertEquals(1, factory.created.single().closes)
    }
    private class Factory(private val failClose: Boolean = false, private val creating: suspend () -> Unit = {}) : ITransport, ITransportConnector {
        var calls = 0; val created = mutableListOf<Wire>()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.p2p"), TransportDeliveryMode.Message, 1200)
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection { calls++; creating(); return Wire(descriptor, failClose).also(created::add) }
    }
    private class Wire(override val descriptor: TransportProviderDescriptor, private val fail: Boolean) : ITransportConnection {
        override val id = ConnectionId.new(); override var state = TransportConnectionState.Connected; @Volatile var closes = 0
        override suspend fun close() { closes++; state = TransportConnectionState.Closing; if (fail) throw IOException("Synthetic close failure"); state = TransportConnectionState.Closed }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Ownership fixture")
        override fun receive(): Flow<ByteArray> = error("Ownership fixture")
    }
}
