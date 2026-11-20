package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import org.junit.Assert.*
import org.junit.Test

class TemporaryAuthorizationTest {
    @Test fun delayedCompletionUsesOriginalTimestampAndCannotRestoreExpiredAccess() {
        var now = 800L
        val peer = PeerId.parse("peer")
        val session = SessionId.parse("session")
        val window = TemporaryAuthorization(peer, session) { now }
        assertFalse(window.recordVerifiedReconnect(peer, session, 1, 801))
        assertNull(window.deadlineUs)
        assertTrue(window.recordVerifiedReconnect(peer, session, 1, 100))
        assertEquals(100 + TemporaryAuthorization.WindowUs, window.deadlineUs)

        val delayed = TemporaryAuthorization(peer, session) { now }
        now = 100 + TemporaryAuthorization.WindowUs
        assertFalse(delayed.recordVerifiedReconnect(peer, session, 1, 100))
        assertFalse(delayed.isActive)
        assertFalse(delayed.recordVerifiedReconnect(peer, session, 2, now))
    }

    @Test fun firstVerifiedReconnectStartsFixedWindowWithoutResurrection() {
        var now = 1_000_000L
        val remote = PeerId.parse("peer")
        val session = SessionId.parse("session")
        val window = TemporaryAuthorization(remote, session) { now }
        assertTrue(window.isActive)
        assertNull(window.deadlineUs)
        now += TemporaryAuthorization.WindowUs * 2
        assertTrue(window.isActive)
        assertFalse(window.recordVerifiedReconnect(PeerId.parse("other"), session, 1, now))
        assertFalse(window.recordVerifiedReconnect(remote, SessionId.parse("other"), 1, now))
        assertNull(window.deadlineUs)
        assertTrue(window.recordVerifiedReconnect(remote, session, 1, now))
        val cutoff = now + TemporaryAuthorization.WindowUs
        assertEquals(cutoff, window.deadlineUs)
        now += 100
        assertTrue(window.recordVerifiedReconnect(remote, session, 1, now))
        assertTrue(window.recordVerifiedReconnect(remote, session, 2, now))
        assertFalse(window.recordVerifiedReconnect(remote, session, 1, now))
        assertEquals(cutoff, window.deadlineUs)
        now = cutoff
        assertFalse(window.isActive)
        assertFalse(window.recordVerifiedReconnect(remote, session, 3, now))
        now--
        assertFalse(window.isActive)
    }

    @Test fun revocationWinsOverLateReceipt() {
        val remote = PeerId.parse("peer")
        val session = SessionId.parse("session")
        val window = TemporaryAuthorization(remote, session) { 10 }
        window.revoke()
        assertFalse(window.recordVerifiedReconnect(remote, session, 1, 10))
        assertFalse(window.isActive)
        assertNull(window.deadlineUs)
    }
}
