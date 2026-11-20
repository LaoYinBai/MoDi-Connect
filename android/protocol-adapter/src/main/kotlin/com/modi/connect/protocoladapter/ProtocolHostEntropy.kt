package com.modi.connect.protocoladapter

import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.ProviderException
import java.security.SecureRandom

internal class ProtocolHostEntropy(private val io: ProtocolHostIo) {
    private val random by lazy { SecureRandom() }

    fun complete(output: ByteArray, now: Long): ByteArray {
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size != 52 || bytes.getShort(0).toInt() != 1 || bytes.getShort(2).toInt() != 13 ||
            !io.owns(output.copyOfRange(12, 28)) || bytes.getInt(28) != 20
        ) throw IOException("Invalid native entropy request")
        val request = bytes.getLong(32)
        val purpose = bytes.getShort(40)
        val count = bytes.getShort(42).toInt()
        val deadline = bytes.getLong(44)
        if (request == 0L || purpose.toInt() !in 3..4 || count != 16 || deadline == 0L)
            throw IOException("Invalid native entropy scope")
        val body = ByteBuffer.allocate(12 + count).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(request).putShort(purpose).putShort(0)
        if (java.lang.Long.compareUnsigned(now, deadline) < 0) {
            val material = ByteArray(count)
            try {
                random.nextBytes(material)
                if (material.any { it != 0.toByte() }) {
                    body.putShort(10, count.toShort())
                    body.put(material)
                }
            } catch (_: ProviderException) {
                // Empty result settles the bounded native request without supplying entropy.
            } finally { material.fill(0) }
        }
        val owned = body.array()
        return try { io.command(20, if (body.position() == owned.size) owned else owned.copyOf(body.position())) }
        finally { owned.fill(0) }
    }
}
