package com.modi.connect.protocoladapter

import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest

/** Supplies verifier setup through the local owner that reserves and borrows the credential. */
internal class ProtocolHostPakeVerifier(private val io: ProtocolHostIo, parameters: ByteArray,
    private val use: (ProtocolHostPairingRequest, String, (ByteArray) -> Unit) -> Boolean) {
    private val parameters = parameters.also { input ->
        require(input.size in 46..301 && input.copyOfRange(0, 16).any { it != 0.toByte() }) {
            "Invalid registered PAKE parameters"
        }
    }.copyOf()
    private val registration = ProtocolHostPairingMaterial.hex(this.parameters.copyOfRange(0, 16))
    private val parametersDigest = ProtocolHostPairingMaterial.hex(MessageDigest.getInstance("SHA-256").digest(this.parameters))

    suspend fun complete(output: ByteArray, now: Long): ProtocolHostReceipt {
        currentCoroutineContext().ensureActive()
        val request = ProtocolHostPairingMaterial.read(io, output, 3, 1)
        var prepared: ByteArray? = null
        var borrowing = true
        try {
            if (java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0 && request.registrationId == registration) {
                val allowed = use(request, parametersDigest) { record ->
                    check(borrowing && prepared == null) { "Unexpected PAKE verifier material" }
                    prepared = prepare(request.operation, record)
                }
                borrowing = false
                check(allowed == (prepared != null)) { "Inconsistent PAKE verifier decision" }
                prepared?.let {
                    val receipt = ProtocolHostReceipt(it, sensitive = true)
                    prepared = null
                    return receipt
                }
            }
            return ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 3, ByteArray(0)))
        } finally {
            borrowing = false
            prepared?.fill(0)
        }
    }

    private fun prepare(operation: Long, record: ByteArray): ByteArray {
        if (record.size != 97) throw IOException("Invalid PAKE verifier record length")
        val material = ByteBuffer.allocate(5 + parameters.size + record.size).order(ByteOrder.LITTLE_ENDIAN)
            .put(2).putShort(parameters.size.toShort()).put(parameters).putShort(record.size.toShort()).put(record).array()
        return try { ProtocolHostPairingMaterial.reply(io, operation, 3, material) } finally { material.fill(0) }
    }

    companion object {
        fun isSetup(output: ByteArray) = ProtocolHostPairingMaterial.matches(output, 3, 1)
    }
}
