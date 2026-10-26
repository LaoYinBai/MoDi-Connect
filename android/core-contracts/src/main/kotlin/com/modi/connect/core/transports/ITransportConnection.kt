package com.modi.connect.core.transports

import com.modi.connect.core.plugins.ConnectionId
import kotlinx.coroutines.flow.Flow

/** Successful local transfer, never a remote delivery acknowledgement. */
data class TransportSendReceipt(val bytesTransferred: Int) {
    init { require(bytesTransferred >= 0) { "Transferred bytes cannot be negative" } }
}

/**
 * Owned by transport/resource host, never business plugins.
 * Message mode preserves each emission; ByteStream does not guarantee framing.
 * Send awaits local transfer/backpressure; failure/cancellation throws, never false success.
 * Caller retains send bytes until completion. Receiver owns each emitted array (no reuse).
 * Close returns only after owned I/O quiesces; cancellation alone is not closure.
 */
interface ITransportConnection {
    val id: ConnectionId
    val descriptor: TransportProviderDescriptor
    val state: TransportConnectionState
    suspend fun send(payload: ByteArray): TransportSendReceipt
    fun receive(): Flow<ByteArray>
    suspend fun close()
}
