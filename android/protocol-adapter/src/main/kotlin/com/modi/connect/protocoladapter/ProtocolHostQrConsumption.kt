package com.modi.connect.protocoladapter

import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

/** Converts a native QR consumption request into a receipt from its local invitation owner. */
internal class ProtocolHostQrConsumption(private val io: ProtocolHostIo,
    private val consume: suspend (ProtocolHostPairingRequest) -> Boolean) {
    suspend fun complete(output: ByteArray, now: Long): ProtocolHostReceipt {
        currentCoroutineContext().ensureActive()
        val request = ProtocolHostPairingMaterial.read(io, output, 1, 2)
        val accepted = java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0 && consume(request)
        return ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 1, byteArrayOf(if (accepted) 1 else 0)))
    }

    companion object {
        fun isConsume(output: ByteArray) = ProtocolHostPairingMaterial.matches(output, 1, 2)
    }
}
