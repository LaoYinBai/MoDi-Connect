package com.modi.connect.protocoladapter

import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

internal object ProtocolHostCompanionCodec {
    private const val WIRE_VERSION: Byte = 1
    private const val REQUEST_KIND: Byte = 1
    private const val DECISION_KIND: Byte = 2
    private const val MAX_MESSAGE = 4096

    fun encodeRequest(sessionBinding: ProtocolSessionBinding, request: ProtocolCompanionRequest): ByteArray {
        check(request.binding == sessionBinding) { "Companion request does not match the current Session binding" }
        require(request.requestId != UUID(0, 0)) { "Invalid companion request ID" }
        require(request.source.isNotBlank() && !request.source.startsWith("file:", ignoreCase = true)) {
            "Invalid companion source"
        }
        require(request.requirements.size in 1..32) { "Companion request requirements must contain 1..32 entries" }

        val out = ByteArrayOutputStream(256)
        out.write(WIRE_VERSION.toInt())
        out.write(REQUEST_KIND.toInt())
        writeUuid(out, request.requestId)
        writeText(out, request.pluginId.value, 128)
        writeText(out, request.source.trim(), 2048)
        out.write(request.requirements.size)
        for (item in request.requirements) {
            require(item.companionPlugin == request.pluginId && item.contractRange.isNotBlank()) {
                "Invalid companion capability requirement"
            }
            writeText(out, item.capabilityId.value, 128)
            writeText(out, item.contractRange, 128)
        }
        val encoded = out.toByteArray()
        require(encoded.size <= MAX_MESSAGE) { "Companion request exceeds native Channel message limit" }
        return encoded
    }

    fun encodeDecision(sessionBinding: ProtocolSessionBinding, decision: ProtocolCompanionDecision): ByteArray {
        check(decision.binding == sessionBinding) { "Companion decision does not match the current Session binding" }
        require(decision.requestId != UUID(0, 0)) { "Invalid companion decision request ID" }
        val buffer = ByteBuffer.allocate(19)
        buffer.put(WIRE_VERSION)
        buffer.put(DECISION_KIND)
        buffer.order(ByteOrder.BIG_ENDIAN).putLong(decision.requestId.mostSignificantBits).putLong(decision.requestId.leastSignificantBits)
        buffer.put(decision.phase.ordinal.toByte())
        return buffer.array()
    }

    fun decode(sessionBinding: ProtocolSessionBinding, payload: ByteArray): ProtocolCompanionEvent {
        if (payload.size !in 19..MAX_MESSAGE || payload[0] != WIRE_VERSION)
            throw IOException("Invalid native companion frame header")
        val kind = payload[1]
        val idBytes = payload.copyOfRange(2, 18)
        if (idBytes.all { it == 0.toByte() })
            throw IOException("Empty native companion request ID")
        val idBuf = ByteBuffer.wrap(idBytes).order(ByteOrder.BIG_ENDIAN)
        val requestId = UUID(idBuf.long, idBuf.long)
        val cursor = ByteBuffer.wrap(payload, 18, payload.size - 18).order(ByteOrder.LITTLE_ENDIAN)

        if (kind == DECISION_KIND) {
            if (cursor.remaining() != 1) throw IOException("Invalid native companion decision length")
            val ordinal = cursor.get().toInt() and 0xff
            val phases = PluginCompanionPhase.entries
            if (ordinal >= phases.size) throw IOException("Unknown native companion phase")
            return ProtocolCompanionDecision(sessionBinding, requestId, phases[ordinal])
        }

        if (kind != REQUEST_KIND)
            throw IOException("Unknown native companion event kind")

        val pluginId = try { PluginId.parse(readText(cursor, 128)) }
        catch (error: Exception) { throw IOException("Invalid native companion plugin ID", error) }
        val rawSource = readText(cursor, 2048)
        if (rawSource.isBlank() || rawSource.startsWith("file:", ignoreCase = true))
            throw IOException("Invalid native companion source")

        if (!cursor.hasRemaining()) throw IOException("Truncated native companion requirements")
        val count = cursor.get().toInt() and 0xff
        if (count !in 1..32) throw IOException("Invalid native companion requirement count")

        val requirements = ArrayList<RemoteCapabilityRequirement>(count)
        repeat(count) {
            val capabilityId = try { CapabilityId.parse(readText(cursor, 128)) }
            catch (error: Exception) { throw IOException("Invalid native companion capability ID", error) }
            val contractRange = readText(cursor, 128)
            if (contractRange.isBlank()) throw IOException("Invalid native companion contract range")
            requirements.add(RemoteCapabilityRequirement(capabilityId, contractRange, pluginId))
        }
        if (cursor.hasRemaining()) throw IOException("Trailing native companion bytes")
        return ProtocolCompanionRequest(sessionBinding, requestId, pluginId, rawSource, requirements)
    }

    private fun writeUuid(out: ByteArrayOutputStream, id: UUID) {
        val buf = ByteBuffer.allocate(16).order(ByteOrder.BIG_ENDIAN)
            .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits)
        out.write(buf.array())
    }

    private fun writeText(out: ByteArrayOutputStream, value: String, maxBytes: Int) {
        require(value.isNotEmpty() && value.none(Char::isISOControl)) { "Invalid companion text field" }
        val bytes = value.encodeToByteArray(throwOnInvalidSequence = true)
        require(bytes.size in 1..maxBytes) { "Companion text field exceeds limit" }
        out.write(bytes.size and 0xff)
        out.write((bytes.size ushr 8) and 0xff)
        out.write(bytes)
    }

    private fun readText(cursor: ByteBuffer, maxBytes: Int): String {
        if (cursor.remaining() < 2) throw IOException("Truncated native companion text length")
        val length = cursor.short.toInt() and 0xffff
        if (length !in 1..maxBytes || cursor.remaining() < length)
            throw IOException("Invalid native companion text length")
        val bytes = ByteArray(length).also(cursor::get)
        val text = try { bytes.decodeToString(throwOnInvalidSequence = true) }
        catch (error: Exception) { throw IOException("Invalid UTF-8 in companion frame", error) }
        if (text.any(Char::isISOControl)) throw IOException("Control character in native companion text")
        return text
    }
}
