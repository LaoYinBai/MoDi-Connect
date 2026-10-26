package com.modi.connect.core.channels

import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.plugins.BusinessInstanceId
import com.modi.connect.core.plugins.ExecutionGeneration
import kotlinx.coroutines.flow.Flow

/**
 * Host-bound business usage; no physical close authority.
 * Release awaits only this binding, is idempotent, and cannot destroy other consumers.
 * Revoked/stale usage fails. Successful send means local transfer, not remote acknowledgement.
 * No lease may be granted without actual wire capability and authorization.
 */
interface IChannelLease {
    val ownerId: BusinessInstanceId
    val sessionId: SessionId
    val channelId: ChannelId
    val generation: ExecutionGeneration
    suspend fun send(payload: ByteArray)
    fun receive(): Flow<ByteArray>
    suspend fun release()
}
