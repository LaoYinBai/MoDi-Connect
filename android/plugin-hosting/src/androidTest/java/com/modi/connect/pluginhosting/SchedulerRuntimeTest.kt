package com.modi.connect.pluginhosting

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

/** Opaque in-memory frames only. Never tests or implements a MoDi wire format. */
class SchedulerRuntimeTest {
    @Test fun resource_scope_stop_preserves_other_usage_of_the_same_connection(): Unit = runBlocking {
        val peer = PeerId.parse("remote"); val sessions = com.modi.connect.sessions.SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire(); val owner = ConnectionLeasePool(sessions).register(peer, wire); val a = com.modi.connect.runtime.OwnedResourceScope(); val b = com.modi.connect.runtime.OwnedResourceScope()
        val one = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1)); val two = one.copy(id = BusinessInstanceId.new())
        owner.acquire(a, session, PluginInstanceId.new(), one, CapabilityId.parse("audio")); val other = owner.acquire(b, session, PluginInstanceId.new(), two, CapabilityId.parse("file"))
        val scheduler = owner.getOrCreateFrameScheduler(64, 32); assertSame(scheduler, owner.getOrCreateFrameScheduler(64, 32))
        val audio = scheduler.openOwnedLane(a, FrameLaneKey(session.getSnapshot().id, one.id, ChannelId.parse("audio/main"), one.generation))
        val file = scheduler.openOwnedLane(b, FrameLaneKey(session.getSnapshot().id, two.id, ChannelId.parse("file/main"), two.generation))
        val first = async { audio.send(byteArrayOf(1)) }; wire.started.await(); val queued = async(start = CoroutineStart.UNDISPATCHED) { file.send(byteArrayOf(2)) }
        val stopped = async(start = CoroutineStart.UNDISPATCHED) { a.stop() }; assertFalse(stopped.isCompleted); assertEquals(0, wire.closes); wire.allow.complete(Unit)
        withTimeout(5000) { first.await(); stopped.await(); queued.await() }
        assertEquals(wire.id, other.getSnapshot().connectionId); assertEquals(0, wire.closes); file.send(byteArrayOf(3)); b.stop()
        assertEquals(1, wire.closes); assertEquals(TransportConnectionState.Closed, wire.state); assertTrue(session.getSnapshot().connections.isEmpty())
    }
    private fun key() = FrameLaneKey(SessionId.parse(UUID.randomUUID().toString()), BusinessInstanceId.new(), ChannelId.parse("test/same-role"), ExecutionGeneration.from(1))
    @Test fun lane_stop_joins_own_write_without_taking_physical_close_authority(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 64, 32); val a = scheduler.openLane(key()); val b = scheduler.openLane(key())
        val first = async { a.send(byteArrayOf(1)) }; wire.started.await(); val other = async(start = CoroutineStart.UNDISPATCHED) { b.send(byteArrayOf(2)) }
        val stop = async(start = CoroutineStart.UNDISPATCHED) { a.close() }; assertFalse(stop.isCompleted); wire.allow.complete(Unit)
        withTimeout(5000) { first.await(); stop.await(); other.await(); scheduler.close() }
        assertEquals(listOf<Byte>(1, 2), wire.sent); assertEquals(0, wire.closes)
    }
    @Test fun queued_caller_cancellation_is_not_a_physical_stream_cancel(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 64, 32); val lane = scheduler.openLane(key())
        val first = async { lane.send(byteArrayOf(1)) }; wire.started.await()
        val queued = launch(start = CoroutineStart.UNDISPATCHED) { lane.send(byteArrayOf(9)) }; queued.cancelAndJoin(); wire.allow.complete(Unit)
        withTimeout(5000) { first.await(); lane.close(); scheduler.close() }; assertEquals(listOf<Byte>(1), wire.sent); assertEquals(0, wire.closes)
    }
    private class Wire : ITransportConnection {
        val started = CompletableDeferred<Unit>(); val allow = CompletableDeferred<Unit>(); val settled = CompletableDeferred<Unit>(); val sent = mutableListOf<Byte>(); var closes = 0
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("fixture.transport"), TransportDeliveryMode.Message, 64)
        override var state = TransportConnectionState.Connected
        override suspend fun send(payload: ByteArray): TransportSendReceipt { try { if (sent.isEmpty()) { started.complete(Unit); allow.await() }; sent.add(payload[0]); return TransportSendReceipt(payload.size) } finally { settled.complete(Unit) } }
        override suspend fun close() { closes++; allow.complete(Unit); if (started.isCompleted) settled.await(); state = TransportConnectionState.Closed }
        override fun receive(): kotlinx.coroutines.flow.Flow<ByteArray> = error("No receive path in scheduler fixture")
    }
}
