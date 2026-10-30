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
import kotlin.coroutines.suspendCoroutine
import kotlin.coroutines.resume

class RecoveryOperationTest {
    @Test fun `owner registry preserves budget across duplicate callers and rejects after close`(): Unit = runBlocking {
        val registry = RecoveryRegistry(); val target = target(); var creations = 0; var calls = 0
        val create: (RecoveryTarget) -> RecoveryOperation = { scope -> creations++; RecoveryOperation(scope, { true }, { true }, { _, _ -> calls++; null }, {}, 0) }
        val first = registry.getOrCreate(target, create); val same = registry.getOrCreate(target.copy(), create)
        assertSame(first, same); first.run(); same.run(); assertEquals(1, creations); assertEquals(5, calls)
        registry.close(); assertTrue(runCatching { registry.getOrCreate(target, create) }.isFailure)
    }
    @Test fun `candidate from another provider is closed instead of changing links`(): Unit = runBlocking {
        val candidate = Wire(); val target = target().copy(provider = TransportProviderId.parse("community.wan"))
        val recovery = RecoveryOperation(target, { true }, { true }, { actual, _ -> assertEquals("community.wan", actual.provider.value); candidate }, {}, 0)
        assertTrue(runCatching { recovery.run() }.isFailure); assertEquals(1, candidate.closes); assertEquals(RecoveryPhase.Faulted, recovery.snapshot.phase); assertEquals(1, recovery.snapshot.attempts); recovery.stop()
    }
    @Test fun `stop before run never prepares connects or notifies`(): Unit = runBlocking {
        val recovery = RecoveryOperation(target(), { error("Must not query") }, { error("Must not prepare") }, { _, _ -> error("Must not connect") }, { error("Must not notify") }, 0)
        recovery.stop(); recovery.run(); recovery.stop(); assertEquals(0, recovery.snapshot.attempts); assertEquals(RecoveryPhase.Cancelled, recovery.snapshot.phase)
    }
    private fun target() = RecoveryTarget(PeerId.parse("confirmed.peer"), SessionId.parse(UUID.randomUUID().toString()), BusinessInstanceId.new(), ExecutionGeneration.from(1), TransportProviderId.parse("transport.lan"))
    @Test fun `five attempts and one failed notification never reset on repeated run`(): Unit = runBlocking {
        var calls = 0; var notices = 0; val target = target()
        val recovery = RecoveryOperation(target, { true }, { true }, { actual, number -> assertEquals(target, actual); assertEquals(++calls, number); null }, { notices++; error("Notification unavailable") }, 0)
        recovery.run(); recovery.run()
        assertEquals(5, calls); assertEquals(1, notices); assertEquals(RecoveryPhase.Exhausted, recovery.snapshot.phase); assertTrue(recovery.snapshot.notificationFailed); recovery.stop()
    }
    @Test fun `failed cleanup or invalidated intent never calls connect`(): Unit = runBlocking {
        var calls = 0
        val recovery = RecoveryOperation(target(), { true }, { false }, { _, _ -> calls++; null }, {}, 0)
        recovery.run(); assertEquals(RecoveryPhase.CleanupBlocked, recovery.snapshot.phase); assertEquals(0, recovery.snapshot.attempts); recovery.stop()
        var valid = true
        val revoked = RecoveryOperation(target(), { valid }, { valid = false; true }, { _, _ -> calls++; null }, {}, 0)
        revoked.run(); assertEquals(RecoveryPhase.Cancelled, revoked.snapshot.phase); assertEquals(0, calls); revoked.stop()
    }
    @Test fun `stop waits for ignoring cancellation attempt and closes its late candidate`(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); val candidate = Wire()
        val recovery = RecoveryOperation(target(), { true }, { true }, { _, _ ->
            withContext(NonCancellable) { entered.complete(Unit); finish.await() }; candidate
        }, { error("Must not notify") }, 0)
        val running = async { recovery.run() }; entered.await(); val stopping = async(start = CoroutineStart.UNDISPATCHED) { recovery.stop() }
        assertFalse(stopping.isCompleted); finish.complete(Unit)
        withTimeout(3000) { stopping.await(); running.await() }
        assertEquals(1, candidate.closes); assertEquals(RecoveryPhase.Cancelled, recovery.snapshot.phase); assertNull(recovery.takeCandidate())
    }
    @Test fun `transport candidate ownership transfers once without claiming authentication`(): Unit = runBlocking {
        val candidate = Wire(); val recovery = RecoveryOperation(target(), { true }, { true }, { _, _ -> candidate }, {}, 0)
        recovery.run(); assertEquals(RecoveryPhase.TransportAvailable, recovery.snapshot.phase); assertSame(candidate, recovery.takeCandidate()); assertNull(recovery.takeCandidate())
        recovery.stop(); assertEquals(0, candidate.closes); candidate.close()
    }
    private class Wire : ITransportConnection {
        var closes = 0
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.lan"), TransportDeliveryMode.Message, 1200)
        override var state = TransportConnectionState.Connected
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Not a data fixture")
        override fun receive(): Flow<ByteArray> = error("Not a data fixture")
    }
}
