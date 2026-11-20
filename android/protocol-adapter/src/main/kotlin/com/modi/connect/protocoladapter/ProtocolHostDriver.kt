package com.modi.connect.protocoladapter

import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal data class ProtocolHostReceipt(val command: ByteArray, val accepted: (() -> Unit)? = null)

/** Drains one owner's native output. The caller owns input scheduling, lifecycle and policy. */
internal class ProtocolHostDriver(
    private val io: ProtocolHostIo,
    private val signer: ProtocolHostSignature,
    private val poll: () -> ByteArray?,
    private val submit: (ByteArray, Long) -> Int,
    private val now: () -> Long,
    private val resolveUsage: (Int, Long) -> ProtocolHostIo? = { _, _ -> null },
    private val beforePoll: () -> ProtocolHostReceipt? = { null },
    private val qrConsumption: ProtocolHostQrConsumption? = null,
    private val host: suspend (Int, ByteArray, Long) -> ProtocolHostReceipt?,
) {
    private val reader = Mutex()
    private val entropy = ProtocolHostEntropy(io)
    private var pending: ProtocolHostReceipt? = null

    suspend fun drain(budget: Int): Boolean = reader.withLock {
        require(budget > 0)
        for (step in 0 until budget) {
            if (pending == null) pending = beforePoll()
            if (pending == null) {
                val output = poll() ?: return@withLock false
                if (output.size < 32) throw IOException("Truncated native output")
                val opcode = (output[2].toInt() and 255) or ((output[3].toInt() and 255) shl 8)
                pending = when (opcode) {
                    1, 9 -> ProtocolHostReceipt(completeIo(output))
                    2 -> ProtocolHostReceipt(signer.complete(output, now))
                    13 -> ProtocolHostReceipt(entropy.complete(output, now()))
                    14 -> if (qrConsumption != null && ProtocolHostQrConsumption.isConsume(output))
                        qrConsumption.complete(output, now()) else host(opcode, output, now())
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

    private suspend fun completeIo(output: ByteArray): ByteArray {
        if (output.size < 52 || !io.owns(output.copyOfRange(12, 28)))
            throw IOException("Native I/O output belongs to another Session")
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        val usage = resolveUsage(bytes.getInt(40), bytes.getLong(44)) ?: io
        return usage.complete(output)
    }
}
