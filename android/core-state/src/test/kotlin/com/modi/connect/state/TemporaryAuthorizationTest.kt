package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import org.junit.Assert.*
import org.junit.Test

class TemporaryAuthorizationTest {
    @Test fun firstVerifiedReconnectStartsFixedWindowWithoutResurrection() {
        var now = 1_000_000L
        val remote = PeerId.parse("peer")
        val session = SessionId.parse("session")
        val window = TemporaryAuthorization(remote, session) { now }
        assertTrue(window.isActive)
        assertNull(window.deadlineUs)
        now += TemporaryAuthorization.WindowUs * 2
        assertTrue(window.isActive)
        assertFalse(window.recordVerifiedReconnect(PeerId.parse("other"), session, 1))
        assertFalse(window.recordVerifiedReconnect(remote, SessionId.parse("other"), 1))
        assertNull(window.deadlineUs)
        assertTrue(window.recordVerifiedReconnect(remote, session, 1))
        val cutoff = now + TemporaryAuthorization.WindowUs
        assertEquals(cutoff, window.deadlineUs)
        now += 100
        assertTrue(window.recordVerifiedReconnect(remote, session, 1))
        assertTrue(window.recordVerifiedReconnect(remote, session, 2))
        assertFalse(window.recordVerifiedReconnect(remote, session, 1))
        assertEquals(cutoff, window.deadlineUs)
        now = cutoff
        assertFalse(window.isActive)
        assertFalse(window.recordVerifiedReconnect(remote, session, 3))
        now--
        assertFalse(window.isActive)
    }

    @Test fun revocationWinsOverLateReceipt() {
        val remote = PeerId.parse("peer")
        val session = SessionId.parse("session")
        val window = TemporaryAuthorization(remote, session) { 10 }
        window.revoke()
        assertFalse(window.recordVerifiedReconnect(remote, session, 1))
        assertFalse(window.isActive)
        assertNull(window.deadlineUs)
    }
}
