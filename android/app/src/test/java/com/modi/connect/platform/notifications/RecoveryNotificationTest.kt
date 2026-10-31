package com.modi.connect.platform.notifications

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class RecoveryNotificationTest {
    @Test fun `five attempts post once without UI and denied permission stays queryable`() = runBlocking {
        var notices = 0
        val target = RecoveryTarget(PeerId.parse("confirmed.peer"), SessionId.parse(UUID.randomUUID().toString()),
            BusinessInstanceId.new(), ExecutionGeneration.from(1), TransportProviderId.parse("transport.lan"))
        val sink = AndroidRecoveryNotificationSink(target) { tag ->
            assertEquals(16, tag.length); notices++; throw SecurityException("denied")
        }
        val recovery = RecoveryOperation(target, { true }, { true }, { _, _ -> null }, sink::notifyExhausted, 0)
        recovery.run(); recovery.run()
        assertEquals(5, recovery.snapshot.attempts); assertEquals(1, notices)
        assertTrue(recovery.snapshot.notificationFailed); assertNotNull(sink.lastFailureCode)
        assertFalse(sink.deliveryConfirmed); recovery.stop()
    }
    @Test fun `notice is target bound and repeated callbacks do not post again`() {
        var notices = 0
        val target = RecoveryTarget(PeerId.parse("confirmed.peer"), SessionId.parse(UUID.randomUUID().toString()),
            BusinessInstanceId.new(), ExecutionGeneration.from(1), TransportProviderId.parse("transport.lan"))
        val sink = AndroidRecoveryNotificationSink(target) { notices++ }
        sink.notifyExhausted(target); sink.notifyExhausted(target)
        assertEquals(1, notices)
        assertTrue(runCatching { sink.notifyExhausted(target.copy(business = BusinessInstanceId.new())) }.isFailure)
    }
}
