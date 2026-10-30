package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class OpaqueFrameSchedulerTest {
    @Test fun `slow peer does not block another connection pump`(): Unit = runBlocking {
        val slow = Wire(); val fast = Wire(); fast.allow.complete(Unit)
        val a = OpaqueFrameScheduler(slow, 64, 32); val b = OpaqueFrameScheduler(fast, 64, 32)
        val stalled = async { a.openLane(key()).send(byteArrayOf(1)) }; slow.started.await()
        try { withTimeout(2000) { b.openLane(key()).send(byteArrayOf(2)) }; assertFalse(stalled.isCompleted) }
        finally { slow.allow.complete(Unit); stalled.await(); a.close(); b.close() }
    }
    @Test fun `total budget includes inflight bytes until actual completion`(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 3, 3); val a = scheduler.openLane(key()); val b = scheduler.openLane(key())
        val first = async { a.send(byteArrayOf(1, 1)) }; wire.started.await()
        assertTrue(runCatching { b.send(byteArrayOf(2, 2)) }.isFailure); wire.allow.complete(Unit); first.await(); b.send(byteArrayOf(2, 2)); scheduler.close()
    }
    @Test fun `physical failure fails queued work without taking physical close authority`(): Unit = runBlocking {
        val wire = Wire(true); val scheduler = OpaqueFrameScheduler(wire, 64, 32)
        val a = scheduler.openLane(key()); val b = scheduler.openLane(key())
        val first = async { runCatching { a.send(byteArrayOf(1)) } }; wire.started.await()
        val queued = async(start = CoroutineStart.UNDISPATCHED) { runCatching { b.send(byteArrayOf(2)) } }; wire.allow.complete(Unit)
        assertTrue(first.await().isFailure); assertTrue(queued.await().isFailure); assertNotNull(scheduler.failure); scheduler.close(); assertEquals(0, wire.closes)
    }
    private fun key() = FrameLaneKey(SessionId.parse(UUID.randomUUID().toString()), BusinessInstanceId.new(), ChannelId.parse("test/same-role"), ExecutionGeneration.from(1))
    @Test fun `lane stop waits owned write and preserves other lane and physical connection`(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 64, 32); val a = scheduler.openLane(key()); val b = scheduler.openLane(key())
        val first = async { a.send(byteArrayOf(1)) }; wire.started.await(); val other = async(start = CoroutineStart.UNDISPATCHED) { b.send(byteArrayOf(2)) }
        val closing = async(start = CoroutineStart.UNDISPATCHED) { a.close() }; assertFalse(closing.isCompleted); assertEquals(0, wire.closes)
        wire.allow.complete(Unit); withTimeout(3000) { first.await(); closing.await(); other.await(); scheduler.close() }
        assertEquals(listOf<Byte>(1, 2), wire.sent); assertEquals(0, wire.closes)
    }
    @Test fun `round robin and bounded owner memory prevent one lane monopolizing a shared sender`(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 8, 4); val a = scheduler.openLane(key()); val b = scheduler.openLane(key())
        val first = async { a.send(byteArrayOf(1)) }; wire.started.await()
        val next = async(start = CoroutineStart.UNDISPATCHED) { a.send(byteArrayOf(3, 3, 3)) }; val other = async(start = CoroutineStart.UNDISPATCHED) { b.send(byteArrayOf(2)) }
        assertTrue(runCatching { a.send(byteArrayOf(9)) }.isFailure); wire.allow.complete(Unit)
        withTimeout(3000) { first.await(); next.await(); other.await(); scheduler.close() }; assertEquals(listOf<Byte>(1, 2, 3), wire.sent)
    }
    @Test fun `cancel queued frame without interrupting current send and reject old generation`(): Unit = runBlocking {
        val wire = Wire(); val scheduler = OpaqueFrameScheduler(wire, 64, 32); val key = key(); val lane = scheduler.openLane(key)
        val first = async { lane.send(byteArrayOf(1)) }; wire.started.await()
        val queued = launch(start = CoroutineStart.UNDISPATCHED) { lane.send(byteArrayOf(9)) }; queued.cancelAndJoin(); wire.allow.complete(Unit)
        withTimeout(3000) { first.await(); lane.close() }; assertEquals(listOf<Byte>(1), wire.sent)
        assertTrue(runCatching { scheduler.openLane(key) }.isFailure)
        scheduler.openLane(key.copy(generation = key.generation.next())).send(byteArrayOf(4)); scheduler.close(); assertEquals(0, wire.closes)
    }
    private class Wire(private val fail: Boolean = false) : ITransportConnection {
        val started = CompletableDeferred<Unit>(); val allow = CompletableDeferred<Unit>(); val sent = mutableListOf<Byte>(); var closes = 0
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("fixture.transport"), TransportDeliveryMode.Message, 64)
        override val state = TransportConnectionState.Connected
        override suspend fun send(payload: ByteArray): TransportSendReceipt { if (sent.isEmpty()) { started.complete(Unit); allow.await() }; if (fail) throw java.io.IOException("Fixture connection lost"); sent.add(payload[0]); return TransportSendReceipt(payload.size) }
        override suspend fun close() { closes++ }
        override fun receive(): Flow<ByteArray> = error("No receive side in scheduler fixture")
    }
}
