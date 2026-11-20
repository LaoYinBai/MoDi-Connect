package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId

/** One runtime-owned temporary authorization. The clock must be monotonic and include suspend. */
class TemporaryAuthorization(
    private val peer: PeerId,
    private val session: SessionId,
    private val nowUs: () -> Long,
) {
    private var lastTime = 0L
    private var lastGeneration = 0L
    private var deadline: Long? = null
    private var revoked = false

    val deadlineUs: Long? @Synchronized get() = deadline
    val isActive: Boolean @Synchronized get() = readActiveTime() != null

    /** Called only by the host after it verifies the exact recovery result. */
    @Synchronized
    fun recordVerifiedReconnect(peer: PeerId, session: SessionId, generation: Long, completedAtUs: Long): Boolean {
        if (peer != this.peer || session != this.session || generation <= 0 || generation < lastGeneration || completedAtUs < 0) {
            return false
        }
        val now = readActiveTime() ?: return false
        if (completedAtUs > now) return false
        if (deadline == null) {
            if (completedAtUs > Long.MAX_VALUE - WindowUs) {
                revoked = true
                return false
            }
            val cutoff = completedAtUs + WindowUs
            deadline = cutoff
            if (now >= cutoff) {
                revoked = true
                return false
            }
        }
        lastGeneration = generation
        return true
    }

    @Synchronized
    fun revoke() {
        revoked = true
    }

    private fun readActiveTime(): Long? {
        if (revoked) return null
        val now = nowUs()
        if (now < lastTime || deadline?.let { now >= it } == true) {
            revoked = true
            return null
        }
        lastTime = now
        return now
    }

    companion object {
        const val WindowUs = 24 * 60 * 60 * 1_000_000L
    }
}
