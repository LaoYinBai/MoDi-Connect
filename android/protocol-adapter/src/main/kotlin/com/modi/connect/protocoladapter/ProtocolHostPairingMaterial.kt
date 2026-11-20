package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal class ProtocolHostPairingRequest(val operation: Long, val peer: PeerId, val registrationId: String,
    val attempt: String, val bindingDigest: String, val deadlineUs: Long)

internal object ProtocolHostPairingMaterial {
    fun matches(output: ByteArray, method: Byte, kind: Byte) =
        output.size >= 42 && output[40] == method && output[41] == kind

    fun read(io: ProtocolHostIo, output: ByteArray, method: Byte, kind: Byte): ProtocolHostPairingRequest {
        val input = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size != 146 || input.getShort(0).toInt() != 1 || input.getShort(2).toInt() != 14 ||
            !io.owns(output.copyOfRange(12, 28)) || input.getInt(28) != 114 || !matches(output, method, kind)
        ) throw IOException("Invalid native pairing material request")
        val operation = input.getLong(32)
        val deadline = input.getLong(138)
        fun fingerprint(start: Int, end: Int): ByteArray = output.copyOfRange(start, end).also { field ->
            if (field.all { it == 0.toByte() }) throw IOException("Invalid native pairing material scope")
        }
        if (operation == 0L || deadline == 0L) throw IOException("Invalid native pairing material scope")
        return ProtocolHostPairingRequest(operation, fingerprint(42, 74).toProtocolPeerId(), hex(fingerprint(74, 90)),
            hex(fingerprint(122, 138)), hex(fingerprint(90, 122)), deadline)
    }

    fun reply(io: ProtocolHostIo, operation: Long, method: Byte, material: ByteArray): ByteArray {
        require(material.size <= 4_104) { "Pairing material exceeds its budget" }
        val body = ByteBuffer.allocate(11 + material.size).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(operation).put(method).putShort(material.size.toShort()).put(material).array()
        return try { io.command(19, body) } finally { body.fill(0) }
    }

    fun hex(bytes: ByteArray) = bytes.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
}
