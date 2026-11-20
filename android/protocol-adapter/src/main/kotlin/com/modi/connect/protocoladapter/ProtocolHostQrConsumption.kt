package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Converts a native QR consumption request into a receipt from its local invitation owner. */
internal class ProtocolHostQrConsumption(private val io: ProtocolHostIo, private val consume: suspend (Request) -> Boolean) {
    class Request internal constructor(val operation: Long, val peer: PeerId, val invitationId: String,
        val attempt: String, val bindingDigest: String, val deadlineUs: Long)

    suspend fun complete(output: ByteArray, now: Long): ProtocolHostReceipt {
        currentCoroutineContext().ensureActive()
        val request = read(output)
        val accepted = java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0 && consume(request)
        val body = ByteBuffer.allocate(12).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(request.operation).put(1).putShort(1).put(if (accepted) 1 else 0).array()
        return ProtocolHostReceipt(io.command(19, body))
    }

    private fun read(output: ByteArray): Request {
        val input = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size != 146 || input.getShort(0).toInt() != 1 || input.getShort(2).toInt() != 14 ||
            !io.owns(output.copyOfRange(12, 28)) || input.getInt(28) != 114 || !isConsume(output)
        ) throw IOException("Invalid native QR consumption request")
        val operation = input.getLong(32)
        val deadline = input.getLong(138)
        fun fingerprint(start: Int, end: Int): ByteArray = output.copyOfRange(start, end).also { field ->
            if (field.all { it == 0.toByte() }) throw IOException("Invalid native QR consumption scope")
        }
        fun hex(bytes: ByteArray) = bytes.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
        if (operation == 0L || deadline == 0L) throw IOException("Invalid native QR consumption scope")
        return Request(operation, fingerprint(42, 74).toProtocolPeerId(), hex(fingerprint(74, 90)),
            hex(fingerprint(122, 138)), hex(fingerprint(90, 122)), deadline)
    }

    companion object {
        fun isConsume(output: ByteArray) = output.size >= 42 && output[40] == 1.toByte() && output[41] == 2.toByte()
    }
}
