package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class ProtocolConnectionUsageTest {
    private val peer = PeerId.parse("remote")
    private fun request() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
    @Test fun `actual byte binding and release preserve another business usage`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire(); val physical = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope(); val fileScope = OwnedResourceScope()
        val owner = PluginInstanceId.new(); val bytes = physical.acquireProtocolUsage(scope, session, owner)
        assertEquals(owner, bytes.ownerId); assertEquals(session.getSnapshot().id, bytes.binding.sessionId)
        assertEquals(session.getSnapshot().connections.single().bindingGeneration, bytes.binding.connectionGeneration)
        assertEquals(peer, bytes.binding.expectedPeer); assertEquals(PeerId.parse("local"), bytes.binding.localPeer)
        val file = physical.acquire(fileScope, session, PluginInstanceId.new(), request(), CapabilityId.parse("test.file"))
        assertEquals(3, bytes.send(byteArrayOf(1, 2, 3)).bytesTransferred); assertArrayEquals(byteArrayOf(4, 5), bytes.receive().first())
        scope.stop(); assertFalse(bytes.isActive); assertEquals(0, wire.closes)
        assertEquals(ConnectionUsePhase.Active, file.getSnapshot().phase); assertEquals(1, session.getSnapshot().connections.size)
        assertTrue(runCatching { bytes.send(byteArrayOf(1)) }.isFailure)
        fileScope.stop(); assertEquals(1, wire.closes); assertTrue(session.getSnapshot().connections.isEmpty())
    } }
    @Test fun `physical connection has one protocol owner and no competing raw scheduler`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire(); val physical = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope()
        physical.acquireProtocolUsage(scope, session, PluginInstanceId.new())
        assertTrue(runCatching { physical.acquireProtocolUsage(scope, session, PluginInstanceId.new()) }.isFailure)
        assertTrue(runCatching { physical.getOrCreateFrameScheduler(8192, 4096) }.isFailure)
        scope.stop(); assertEquals(1, wire.closes)
    } }
    @Test fun `stop waits real io cleanup without closing another usage`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val entered = CompletableDeferred<Unit>(); val cleanup = CompletableDeferred<Unit>(); val wire = Wire().apply {
            sendBytes = { entered.complete(Unit); try { awaitCancellation() } finally { withContext(NonCancellable) { cleanup.await() } } }
        }
        val physical = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope(); val fileScope = OwnedResourceScope()
        val bytes = physical.acquireProtocolUsage(scope, session, PluginInstanceId.new())
        physical.acquire(fileScope, session, PluginInstanceId.new(), request(), CapabilityId.parse("test.file"))
        val sending = async { bytes.send(byteArrayOf(1)) }; entered.await(); val stopping = async { bytes.release() }; yield()
        assertFalse(stopping.isCompleted); assertEquals(0, wire.closes); cleanup.complete(Unit)
        assertTrue(runCatching { sending.await() }.isFailure); stopping.await(); assertEquals(0, wire.closes)
        scope.stop(); fileScope.stop(); assertEquals(1, wire.closes)
    } }
    @Test fun `foreign session rejected and failed close retained`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire().apply { failClose = true }; val physical = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope()
        val foreign = SessionRegistry(PeerId.parse("local")).open(peer, PluginInstanceId.new())
        assertTrue(runCatching { physical.acquireProtocolUsage(scope, foreign, PluginInstanceId.new()) }.isFailure)
        val bytes = physical.acquireProtocolUsage(scope, session, PluginInstanceId.new())
        assertTrue(runCatching { bytes.release() }.exceptionOrNull() is IOException); assertFalse(bytes.isActive)
        assertEquals(1, session.getSnapshot().connections.size)
        assertTrue(runCatching { physical.acquireProtocolUsage(scope, session, PluginInstanceId.new()) }.isFailure)
        assertTrue(runCatching { scope.stop() }.isFailure); assertEquals(1, wire.closes)
    } }
    @Test fun `pool shutdown drains one reader and competing reader is rejected`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val entered = CompletableDeferred<Unit>(); val wire = Wire().apply { reading = entered }; val pool = ConnectionLeasePool(sessions)
        val physical = pool.register(peer, wire); val scope = OwnedResourceScope(); val bytes = physical.acquireProtocolUsage(scope, session, PluginInstanceId.new())
        val receiving = async { bytes.receive().collect() }; entered.await()
        assertTrue(runCatching { bytes.receive().first() }.isFailure)
        val closing = async { pool.close() }; assertTrue(runCatching { receiving.await() }.isFailure)
        closing.await(); scope.stop(); assertEquals(1, wire.closes)
    } }
    private class Wire : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.wan"), TransportDeliveryMode.Message, 4096)
        override var state = TransportConnectionState.Connected
        var closes = 0; var failClose = false; var sendBytes: (suspend (ByteArray) -> TransportSendReceipt)? = null
        var reading: CompletableDeferred<Unit>? = null
        override suspend fun send(payload: ByteArray) = sendBytes?.invoke(payload) ?: TransportSendReceipt(payload.size)
        override fun receive(): Flow<ByteArray> = flow { reading?.let { it.complete(Unit); awaitCancellation() }; emit(byteArrayOf(4, 5)) }
        override suspend fun close() { closes++; if (failClose) throw IOException("Synthetic close failure"); state = TransportConnectionState.Closed }
    }
}
