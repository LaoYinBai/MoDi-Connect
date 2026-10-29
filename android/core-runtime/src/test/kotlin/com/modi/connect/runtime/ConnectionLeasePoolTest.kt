package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class ConnectionLeasePoolTest {
    private val peer = PeerId.parse("remote")
    private val sessions = SessionRegistry(PeerId.parse("local"))
    private fun request() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
    private val audio = CapabilityId.parse("audio")
    private val file = CapabilityId.parse("file")
    @Test fun `acquire racing last release never reuses closing connection`(): Unit = runBlocking {
        repeat(32) {
            val session = sessions.open(peer, PluginInstanceId.new()); val wire = FakeConnection(); val owner = ConnectionLeasePool(sessions).register(peer, wire)
            val a = OwnedResourceScope(); val b = OwnedResourceScope(); val first = owner.acquire(a, session, PluginInstanceId.new(), request(), audio)
            val start = CompletableDeferred<Unit>()
            val release = async(Dispatchers.Default) { start.await(); first.release() }
            val acquire = async(Dispatchers.Default) { start.await(); try { owner.acquire(b, session, PluginInstanceId.new(), request(), file) } catch (_: IllegalStateException) { null } }
            start.complete(Unit); val second = acquire.await(); release.await()
            if (second != null) { assertEquals(0, wire.closeCalls); second.release() }
            assertEquals(1, wire.closeCalls); assertTrue(session.getSnapshot().connections.isEmpty()); a.stop(); b.stop()
        }
    }
    @Test fun `pool shutdown starts other cleanup when one is stuck`(): Unit = runBlocking {
        val pool = ConnectionLeasePool(sessions); val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); val otherClosed = CompletableDeferred<Unit>()
        pool.register(peer, FakeConnection { entered.complete(Unit); finish.await() })
        pool.register(peer, FakeConnection { otherClosed.complete(Unit) })
        val closing = async { pool.close() }
        try { withTimeout(5000) { entered.await() }; withTimeout(2000) { otherClosed.await() }; assertFalse(closing.isCompleted) }
        finally { finish.complete(Unit); closing.await() }
    }
    @Test fun `registration and rollback errors are both retained`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new()); val scope = OwnedResourceScope(); scope.stop()
        val pool = ConnectionLeasePool(sessions); val owner = pool.register(peer, FakeConnection { throw IOException("rollback failed") })
        try { owner.acquire(scope, session, PluginInstanceId.new(), request(), audio); fail("Expected registration failure") }
        catch (error: IllegalStateException) { assertTrue(error.suppressed.any { it is IOException }) }
        assertEquals(1, session.getSnapshot().connections.size); expectFailure<IllegalStateException> { pool.close() }
    }
    @Test fun `pool shutdown closes unused and shared connections and rejects new registration`(): Unit = runBlocking {
        val pool = ConnectionLeasePool(sessions); val unused = FakeConnection(); val used = FakeConnection(); pool.register(peer, unused)
        val session = sessions.open(peer, PluginInstanceId.new()); val scope = OwnedResourceScope()
        val lease = pool.register(peer, used).acquire(scope, session, PluginInstanceId.new(), request(), audio)
        pool.close(); pool.close(); assertEquals(1, unused.closeCalls); assertEquals(1, used.closeCalls)
        assertTrue(session.getSnapshot().connections.isEmpty()); assertEquals(ConnectionUsePhase.Revoked, lease.getSnapshot().phase)
        expectFailure<IllegalStateException> { pool.register(peer, FakeConnection()) }; scope.stop()
    }
    @Test fun `cancelled wait keeps close owned and binding until cleanup`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = FakeConnection { entered.complete(Unit); finish.await() }; val scope = OwnedResourceScope()
        val lease = ConnectionLeasePool(sessions).register(peer, wire).acquire(scope, session, PluginInstanceId.new(), request(), audio)
        val release = async { lease.release() }; withTimeout(5000) { entered.await() }; release.cancelAndJoin()
        try { assertEquals(1, session.getSnapshot().connections.size) } finally { finish.complete(Unit) }
        assertEquals(ConnectionUsePhase.Released, lease.release().phase); assertEquals(1, wire.closeCalls); scope.stop()
    }
    @Test fun `close return without Closed state is quarantined`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new()); val scope = OwnedResourceScope(); val wire = FakeConnection(confirmClosed = false)
        val lease = ConnectionLeasePool(sessions).register(peer, wire).acquire(scope, session, PluginInstanceId.new(), request(), audio)
        expectFailure<IllegalStateException> { lease.release() }; assertEquals(ConnectionUsePhase.ReleaseFailed, lease.getSnapshot().phase)
        assertEquals(1, session.getSnapshot().connections.size); expectFailure<OwnedCleanupException> { scope.stop() }
    }

    @Test fun `scope stop releases only its usage and registration failure rolls back`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new()); val pool = ConnectionLeasePool(sessions)
        val wire = FakeConnection(); val owner = pool.register(peer, wire)
        val a = OwnedResourceScope(); val b = OwnedResourceScope()
        owner.acquire(a, session, PluginInstanceId.new(), request(), audio)
        val other = owner.acquire(b, session, PluginInstanceId.new(), request(), file)
        a.stop(); assertEquals(0, wire.closeCalls); assertEquals(ConnectionUsePhase.Active, other.getSnapshot().phase)
        b.stop(); assertEquals(1, wire.closeCalls)
        val stopped = OwnedResourceScope(); stopped.stop(); val second = FakeConnection()
        expectFailure<IllegalStateException> { pool.register(peer, second).acquire(stopped, session, PluginInstanceId.new(), request(), audio) }
        assertEquals(1, second.closeCalls); assertTrue(session.getSnapshot().connections.isEmpty())
    }
    @Test fun `later close failure cannot retroactively fail released consumer`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new())
        val owner = ConnectionLeasePool(sessions).register(peer, FakeConnection { throw IOException("synthetic failure") })
        val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val first = owner.acquire(a, session, PluginInstanceId.new(), request(), audio)
        val last = owner.acquire(b, session, PluginInstanceId.new(), request(), file)
        first.release(); expectFailure<IOException> { last.release() }
        assertEquals(ConnectionUsePhase.Released, first.getSnapshot().phase); assertNull(first.getSnapshot().cleanupFailure)
        assertEquals(ConnectionUsePhase.ReleaseFailed, last.getSnapshot().phase); assertNotNull(last.getSnapshot().cleanupFailure)
        a.stop(); expectFailure<OwnedCleanupException> { b.stop() }
    }
    @Test fun `business release cannot close another session usage`(): Unit = runBlocking {
        val first = sessions.open(peer, PluginInstanceId.new()); val second = sessions.open(peer, PluginInstanceId.new())
        val wire = FakeConnection(); val owner = ConnectionLeasePool(sessions).register(peer, wire)
        val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val one = owner.acquire(a, first, PluginInstanceId.new(), request(), audio)
        val two = owner.acquire(b, second, PluginInstanceId.new(), request(), file)
        one.release(); assertEquals(0, wire.closeCalls); first.requestClose(); first.completeClose()
        assertEquals(1, second.getSnapshot().connections.size); two.release(); assertEquals(1, wire.closeCalls)
        assertTrue(second.getSnapshot().connections.isEmpty()); a.stop(); b.stop()
    }
    @Test fun `last release waits real close and rejects closing connection`(): Unit = runBlocking {
        val finish = CompletableDeferred<Unit>(); val entered = CompletableDeferred<Unit>()
        val session = sessions.open(peer, PluginInstanceId.new()); val wire = FakeConnection { entered.complete(Unit); finish.await() }
        val owner = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope()
        val lease = owner.acquire(scope, session, PluginInstanceId.new(), request(), audio)
        val release = async { lease.release() }; withTimeout(5000) { entered.await() }
        try {
            assertFalse(release.isCompleted); assertEquals(1, session.getSnapshot().connections.size)
            expectFailure<IllegalStateException> { owner.acquire(scope, session, PluginInstanceId.new(), request(), file) }
        } finally { finish.complete(Unit) }
        assertEquals(ConnectionUsePhase.Released, release.await().phase); scope.stop()
    }
    @Test fun `failed close is quarantined and cannot report success`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new()); val wire = FakeConnection { throw IOException("synthetic close failure") }
        val owner = ConnectionLeasePool(sessions).register(peer, wire); val scope = OwnedResourceScope()
        val lease = owner.acquire(scope, session, PluginInstanceId.new(), request(), audio)
        expectFailure<IOException> { lease.release() }
        assertEquals(ConnectionUsePhase.ReleaseFailed, lease.getSnapshot().phase); assertEquals(1, session.getSnapshot().connections.size)
        expectFailure<IllegalStateException> { owner.acquire(scope, session, PluginInstanceId.new(), request(), file) }
        expectFailure<OwnedCleanupException> { scope.stop() }
    }
    @Test fun `fault revocation retains reason and cannot close different connection`(): Unit = runBlocking {
        val session = sessions.open(peer, PluginInstanceId.new()); val pool = ConnectionLeasePool(sessions)
        val one = FakeConnection(); val two = FakeConnection(); val a = pool.register(peer, one); val b = pool.register(peer, two)
        val firstScope = OwnedResourceScope(); val secondScope = OwnedResourceScope()
        val first = a.acquire(firstScope, session, PluginInstanceId.new(), request(), audio)
        val second = b.acquire(secondScope, session, PluginInstanceId.new(), request(), file)
        a.revoke(PluginFailure(PluginFailureCode.Unavailable, "Synthetic external revocation"))
        assertEquals(ConnectionUsePhase.Revoked, first.getSnapshot().phase); assertNotNull(first.getSnapshot().failure)
        assertEquals(ConnectionUsePhase.Revoked, first.release().phase)
        assertEquals(0, two.closeCalls); assertEquals(ConnectionUsePhase.Active, second.getSnapshot().phase)
        second.release(); firstScope.stop(); secondScope.stop()
    }
    private suspend inline fun <reified T : Throwable> expectFailure(block: suspend () -> Unit) {
        try { block() } catch (error: Throwable) { if (error is T) return else throw error }
        fail("Expected ${T::class.java.simpleName}")
    }
    private class FakeConnection(private val confirmClosed: Boolean = true, private val cleanup: suspend () -> Unit = {}) : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.transport"), TransportDeliveryMode.Message, 1024)
        @Volatile override var state = TransportConnectionState.Connected
        var closeCalls = 0
        override suspend fun close() { closeCalls++; state = TransportConnectionState.Closing; cleanup(); if (confirmClosed) state = TransportConnectionState.Closed }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Lifecycle-only fixture")
        override fun receive(): Flow<ByteArray> = error("Lifecycle-only fixture")
    }
}
