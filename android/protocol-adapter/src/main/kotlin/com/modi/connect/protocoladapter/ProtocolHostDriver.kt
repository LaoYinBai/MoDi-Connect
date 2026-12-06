package com.modi.connect.protocoladapter

import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal data class ProtocolHostReceipt(val command: ByteArray, val sensitive: Boolean = false, val accepted: (() -> Unit)? = null) {
    override fun toString() = "ProtocolHostReceipt"

    fun clearSensitiveCommand() {
        if (sensitive) command.fill(0)
    }
}

/** Drains one owner's native output. The caller owns input scheduling, lifecycle and policy. */
internal class ProtocolHostDriver(
    private val io: ProtocolHostIo,
    private val signer: ProtocolHostSignature,
    private val poll: () -> ByteArray?,
    private val submit: (ByteArray, Long) -> Int,
    private val now: () -> Long,
    private val resolveUsage: (Int, Long) -> ProtocolHostIo? = { _, _ -> null },
    private val beforePoll: () -> ProtocolHostReceipt? = { null },
    private val qrPairing: ProtocolHostQrPairing? = null,
    private val pakeVerifier: ProtocolHostPakeVerifier? = null,
    private val host: suspend (Int, ByteArray, Long) -> ProtocolHostReceipt?,
) {
    private val reader = Mutex()
    private val entropy = ProtocolHostEntropy(io)
    private val deferred = ArrayDeque<PendingReceipt>()
    private var pending: PendingReceipt? = null
    private var stopping = false
    private var closed = false

    suspend fun requestStop(stopNative: () -> Unit) = reader.withLock {
        check(!closed) { "Protocol host driver is closed" }
        stopping = true
        // Native never accepted a maintenance command that returned backpressure.
        if (pending?.maintenance == true) advancePending()
        stopNative()
    }

    suspend fun drain(budget: Int): Boolean = reader.withLock {
        require(budget > 0)
        check(!closed) { "Protocol host driver is closed" }
        var skipMaintenance = false
        var step = 0
        while (step < budget) {
            if (pending == null && deferred.isNotEmpty()) {
                pending = deferred.removeFirst()
            }
            if (pending == null && !stopping && !skipMaintenance) {
                beforePoll()?.let { pending = PendingReceipt(it, authorizationAttempt = null, maintenance = true) }
            }
            if (pending == null) {
                val polled = pollNextReceipt() ?: return@withLock false
                val next = polled.receipt
                if (next == null) {
                    step++
                    continue
                }
                pending = next
            }
            val current = pending ?: continue
            val receipt = current.receipt
            val origin = current.authorizationAttempt
            val requiresActiveAttempt = receipt.sensitive || origin != null
            val status = try {
                if (requiresActiveAttempt) {
                    if (origin?.isCancelled == true) origin.ensureActive()
                    currentCoroutineContext().ensureActive()
                }
                submit(receipt.command, now())
            } catch (error: Throwable) {
                if (requiresActiveAttempt) advancePending()
                throw error
            }
            if (status == 5) {
                if (current.maintenance) {
                    advancePending()
                    skipMaintenance = true
                    step++
                    continue
                }
                // A pending authorization/control receipt can stall behind an unread IO/sign output.
                var unblocked = false
                while (step + 1 < budget) {
                    step++
                    val polled = pollNextReceipt() ?: return@withLock true
                    val next = polled.receipt ?: continue
                    deferred.addLast(current)
                    pending = next
                    unblocked = true
                    break
                }
                if (unblocked) continue
                return@withLock true
            }
            advancePending()
            if (status != 0) throw IOException("Native host receipt rejected: status $status")
            receipt.accepted?.invoke()
            step++
        }
        true
    }

    private suspend fun pollNextReceipt(): PollOutcome? {
        val output = poll() ?: return null
        if (output.size < 32) throw IOException("Truncated native output")
        val opcode = (output[2].toInt() and 255) or ((output[3].toInt() and 255) shl 8)
        val receipt = when (opcode) {
            1, 9 -> ProtocolHostReceipt(completeIo(output))
            2 -> ProtocolHostReceipt(signer.complete(output, now))
            13 -> ProtocolHostReceipt(entropy.complete(output, now()), sensitive = true)
            14 -> when {
                qrPairing != null && ProtocolHostQrPairing.isQr(output) -> qrPairing.complete(output, now())
                pakeVerifier != null && ProtocolHostPakeVerifier.isSetup(output) -> pakeVerifier.complete(output, now())
                else -> host(opcode, output, now())
            }
            else -> host(opcode, output, now())
        } ?: return PollOutcome(null)
        // Capture the attempt providing admission policy, SAS consent or pairing material.
        val origin = if (opcode == 3 || opcode == 4 || opcode == 14) {
            currentCoroutineContext()[Job]
        } else {
            null
        }
        return PollOutcome(PendingReceipt(receipt, origin, maintenance = false))
    }

    suspend fun close() = withContext(NonCancellable) {
        reader.withLock {
            closed = true
            clearAllPending()
        }
    }

    private fun advancePending() {
        pending?.receipt?.clearSensitiveCommand()
        pending = if (deferred.isEmpty()) null else deferred.removeFirst()
    }

    private fun clearAllPending() {
        pending?.receipt?.clearSensitiveCommand()
        pending = null
        while (deferred.isNotEmpty()) {
            deferred.removeFirst().receipt.clearSensitiveCommand()
        }
    }

    private class PollOutcome(val receipt: PendingReceipt?)

    private data class PendingReceipt(
        val receipt: ProtocolHostReceipt,
        val authorizationAttempt: Job?,
        val maintenance: Boolean,
    )

    private suspend fun completeIo(output: ByteArray): ByteArray {
        if (output.size < 52 || !io.owns(output.copyOfRange(12, 28)))
            throw IOException("Native I/O output belongs to another Session")
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        val usage = resolveUsage(bytes.getInt(40), bytes.getLong(44)) ?: io
        return usage.complete(output)
    }
}
