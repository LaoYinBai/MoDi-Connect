package com.modi.connect.pluginhosting

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

/** ART lifecycle/logic evidence only. No physical connect, wire, notification delivery or business resume. */
class RecoveryRuntimeTest {
    private fun target() = RecoveryTarget(PeerId.parse("confirmed.peer"), SessionId.parse(UUID.randomUUID().toString()), BusinessInstanceId.new(), ExecutionGeneration.from(1), TransportProviderId.parse("transport.lan"))
    @Test fun five_attempt_budget_survives_duplicate_observers_and_notification_failure(): Unit = runBlocking {
        var calls = 0; var notices = 0
        val registry = RecoveryRegistry(); val target = target()
        val recovery = registry.getOrCreate(target) { RecoveryOperation(it, { true }, { true }, { _, number -> assertEquals(++calls, number); null }, { notices++; error("Fixture notice unavailable") }, 0) }
        assertSame(recovery, registry.getOrCreate(target.copy()) { error("Duplicate observer must not recreate budget") })
        withTimeout(5000) { coroutineScope { launch { recovery.run() }; launch { recovery.run() } } }
        recovery.run(); assertEquals(5, calls); assertEquals(1, notices); assertTrue(recovery.snapshot.notificationFailed)
        assertEquals(RecoveryPhase.Exhausted, recovery.snapshot.phase); registry.close()
    }
    @Test fun stopped_owner_joins_and_closes_late_candidate(): Unit = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>(); val wire = Wire()
        val recovery = RecoveryOperation(target(), { true }, { true }, { _, _ -> withContext(NonCancellable) { entered.complete(Unit); finish.await() }; wire }, {}, 0)
        val running = async { recovery.run() }; withTimeout(5000) { entered.await() }
        val stopping = async(start = CoroutineStart.UNDISPATCHED) { recovery.stop() }; assertFalse(stopping.isCompleted); finish.complete(Unit)
        withTimeout(5000) { stopping.await(); running.await() }
        assertEquals(RecoveryPhase.Cancelled, recovery.snapshot.phase); assertEquals(1, wire.closes); assertNull(recovery.takeCandidate())
    }
    private class Wire : ITransportConnection {
        var closes = 0
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.lan"), TransportDeliveryMode.Message, 1200)
        override var state = TransportConnectionState.Connected
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("No transport in logic probe")
        override fun receive(): kotlinx.coroutines.flow.Flow<ByteArray> = error("No transport in logic probe")
    }
}
