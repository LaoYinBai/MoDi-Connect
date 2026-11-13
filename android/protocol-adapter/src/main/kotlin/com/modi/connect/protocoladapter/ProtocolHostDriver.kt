package com.modi.connect.protocoladapter

import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException

/** Drains one owner's native output. The caller owns input scheduling, lifecycle and policy. */
internal class ProtocolHostDriver(
    private val io: ProtocolHostIo,
    private val signer: ProtocolHostSignature,
    private val poll: () -> ByteArray?,
    private val submit: (ByteArray, Long) -> Int,
    private val now: () -> Long,
    private val host: suspend (Int, ByteArray, Long) -> ByteArray?,
) {
    private val reader = Mutex()
    private var pending: ByteArray? = null

    suspend fun drain(budget: Int): Boolean = reader.withLock {
        require(budget > 0)
        for (step in 0 until budget) {
            if (pending == null) {
                val output = poll() ?: return@withLock false
                if (output.size < 32) throw IOException("Truncated native output")
                val opcode = (output[2].toInt() and 255) or ((output[3].toInt() and 255) shl 8)
                pending = when (opcode) {
                    1, 9 -> io.complete(output)
                    2 -> signer.complete(output, now)
                    else -> host(opcode, output, now())
                }
            }
            val receipt = pending ?: continue
            when (val status = submit(receipt, now())) {
                0 -> pending = null
                5 -> return@withLock true
                else -> throw IOException("Native host receipt rejected: status $status")
            }
        }
        true
    }
}
