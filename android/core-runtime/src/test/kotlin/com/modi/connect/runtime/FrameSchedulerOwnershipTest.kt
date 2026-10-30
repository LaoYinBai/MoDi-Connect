package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.FrameLaneKey
import com.modi.connect.sessions.SessionRegistry
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class FrameSchedulerOwnershipTest {
    @Test fun `one usage stops only its lane while shared connection and other usage remain`(): Unit = runBlocking {
        val peer = PeerId.parse("remote"); val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire(); val owner = ConnectionLeasePool(sessions).register(peer, wire); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val one = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1)); val two = one.copy(id = BusinessInstanceId.new())
        owner.acquire(a, session, PluginInstanceId.new(), one, CapabilityId.parse("audio")); val other = owner.acquire(b, session, PluginInstanceId.new(), two, CapabilityId.parse("file"))
        val sender = owner.getOrCreateFrameScheduler(64, 32); assertSame(sender, owner.getOrCreateFrameScheduler(64, 32)); assertTrue(runCatching { owner.getOrCreateFrameScheduler(32, 16) }.isFailure)
        val audio = sender.openOwnedLane(a, FrameLaneKey(session.getSnapshot().id, one.id, ChannelId.parse("audio/main"), one.generation))
        val file = sender.openOwnedLane(b, FrameLaneKey(session.getSnapshot().id, two.id, ChannelId.parse("file/main"), two.generation))
        val first = async { audio.send(byteArrayOf(1)) }; wire.started.await(); val queued = async(start = CoroutineStart.UNDISPATCHED) { file.send(byteArrayOf(2)) }
        val stop = async(start = CoroutineStart.UNDISPATCHED) { a.stop() }; assertFalse(stop.isCompleted); assertEquals(0, wire.closeCalls); wire.allow.complete(Unit)
        withTimeout(3000) { first.await(); stop.await(); queued.await() }
        assertEquals(0, wire.closeCalls); assertEquals(wire.id, other.getSnapshot().connectionId)
        file.send(byteArrayOf(3)); b.stop(); assertEquals(1, wire.closeCalls); assertEquals(TransportConnectionState.Closed, wire.state); assertTrue(session.getSnapshot().connections.isEmpty())
    }
    @Test fun `last usage interrupts native io before joining scheduler`(): Unit = runBlocking {
        val peer = PeerId.parse("remote"); val sessions = SessionRegistry(PeerId.parse("local")); val session = sessions.open(peer, PluginInstanceId.new())
        val wire = Wire(); val owner = ConnectionLeasePool(sessions).register(peer, wire); val resources = OwnedResourceScope()
        val request = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
        val usage = owner.acquire(resources, session, PluginInstanceId.new(), request, CapabilityId.parse("test"))
        val scheduler = owner.getOrCreateFrameScheduler(64, 32); val lane = scheduler.openLane(FrameLaneKey(session.getSnapshot().id, request.id, ChannelId.parse("test/main"), request.generation))
        val sending = async { lane.send(byteArrayOf(1)) }; wire.started.await()
        withTimeout(3000) { usage.release(); sending.await(); lane.close() }
        assertEquals(1, wire.closeCalls); assertTrue(runCatching { owner.getOrCreateFrameScheduler(64, 32) }.isFailure); resources.stop()
    }
    private class Wire : ITransportConnection {
        val started = CompletableDeferred<Unit>(); val allow = CompletableDeferred<Unit>(); val settled = CompletableDeferred<Unit>(); var closeCalls = 0
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("fixture.transport"), TransportDeliveryMode.Message, 64)
        override var state = TransportConnectionState.Connected
        override suspend fun send(payload: ByteArray): TransportSendReceipt { started.complete(Unit); try { allow.await(); return TransportSendReceipt(payload.size) } finally { settled.complete(Unit) } }
        override suspend fun close() { closeCalls++; allow.complete(Unit); if (started.isCompleted) settled.await(); state = TransportConnectionState.Closed }
        override fun receive(): kotlinx.coroutines.flow.Flow<ByteArray> = error("No receive fixture")
    }
}
