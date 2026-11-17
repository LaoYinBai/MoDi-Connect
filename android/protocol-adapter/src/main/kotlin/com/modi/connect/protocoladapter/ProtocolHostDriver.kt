package com.modi.connect.protocoladapter

import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException

internal data class ProtocolHostReceipt(val command: ByteArray, val accepted: (() -> Unit)? = null)

/** Drains one owner's native output. The caller owns input scheduling, lifecycle and policy. */
internal class ProtocolHostDriver(
    private val io: ProtocolHostIo,
    private val signer: ProtocolHostSignature,
    private val poll: () -> ByteArray?,
    private val submit: (ByteArray, Long) -> Int,
    private val now: () -> Long,
    private val host: suspend (Int, ByteArray, Long) -> ProtocolHostReceipt?,
) {
    private val reader = Mutex()
    private val entropy = ProtocolHostEntropy(io)
    private var pending: ProtocolHostReceipt? = null

    suspend fun drain(budget: Int): Boolean = reader.withLock {
        require(budget > 0)
        for (step in 0 until budget) {
            if (pending == null) {
                val output = poll() ?: return@withLock false
                if (output.size < 32) throw IOException("Truncated native output")
                val opcode = (output[2].toInt() and 255) or ((output[3].toInt() and 255) shl 8)
                pending = when (opcode) {
                    1, 9 -> ProtocolHostReceipt(io.complete(output))
                    2 -> ProtocolHostReceipt(signer.complete(output, now))
                    13 -> ProtocolHostReceipt(entropy.complete(output, now()))
                    else -> host(opcode, output, now())
                }
            }
            val receipt = pending ?: continue
            val status = submit(receipt.command, now())
            if (status == 5) return@withLock true
            pending = null
            if (status != 0) throw IOException("Native host receipt rejected: status $status")
            receipt.accepted?.invoke()
        }
        true
    }
}
