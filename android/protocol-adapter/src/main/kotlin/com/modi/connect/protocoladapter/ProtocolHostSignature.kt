package com.modi.connect.protocoladapter

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Only the key selected for this local identity can sign an owned native request. */
internal class ProtocolHostSignature(
    private val io: ProtocolHostIo,
    instance: ByteArray,
    key: ByteArray,
    private val sign: suspend (ByteArray) -> ByteArray,
) {
    private val owner = instance.copyOf()
    private val ownedKey = key.copyOf()
    init { require(instance.size == 16 && key.size in 1..128) }

    suspend fun complete(output: ByteArray, now: () -> Long): ByteArray {
        if (output.size < 55) throw IOException("Truncated native signing request")
        val input = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (input.getShort(0).toInt() != 1 || input.getShort(2).toInt() != 2 ||
            input.getInt(28) != output.size - 32 || !owner.contentEquals(output.copyOfRange(12, 28))
        ) throw IOException("Invalid native signing request")
        val operation = input.getLong(32)
        val purpose = input.getShort(40).toInt()
        val keyLength = input.getShort(42).toInt() and 65535
        if (operation == 0L || keyLength !in 1..128 || output.size < 54 + keyLength)
            throw IOException("Invalid native signing scope")
        val requestKey = output.copyOfRange(44, 44 + keyLength)
        val deadline = input.getLong(44 + keyLength)
        val count = input.getShort(52 + keyLength).toInt() and 65535
        if (count !in 1..4096 || count != output.size - 54 - keyLength)
            throw IOException("Invalid native signing bytes")
        var signature = ByteArray(0)
        suspend fun expired() = !currentCoroutineContext().isActive ||
            java.lang.Long.compareUnsigned(now(), deadline) >= 0
        val outcome = when {
            purpose != 1 || !requestKey.contentEquals(ownedKey) -> 1
            expired() -> 3
            else -> try {
                val result = sign(output.copyOfRange(54 + keyLength, output.size))
                when {
                    expired() -> 3
                    result.size != 64 -> 4
                    else -> { signature = result; 0 }
                }
            } catch (_: CancellationException) { 3 }
            catch (_: Exception) { 4 }
        }
        val response = ByteBuffer.allocate(13 + requestKey.size + signature.size).order(ByteOrder.LITTLE_ENDIAN)
        response.putLong(operation).put(outcome.toByte()).putShort(requestKey.size.toShort()).put(requestKey)
            .putShort(signature.size.toShort()).put(signature)
        return io.command(8, response.array())
    }
}
