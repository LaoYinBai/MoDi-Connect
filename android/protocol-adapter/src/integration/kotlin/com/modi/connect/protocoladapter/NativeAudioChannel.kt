package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelProperties
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

internal class NativeAudioChannel(
    private val io: ProtocolHostIo,
    private val instance: ByteArray,
    provider: String,
    incoming: Boolean,
) {
    private val providerId = provider.encodeToByteArray()
    private val direction = if (incoming) 1 else 0
    private val mask = (1 shl direction).toByte()

    fun open(business: UUID): ByteArray {
        val fields = listOf(
            ProtocolHostCapabilities.AUDIO_SERVICE.encodeToByteArray(),
            ProtocolHostCapabilities.AUDIO_VERSION.encodeToByteArray(),
            "audio.primary".encodeToByteArray(),
        )
        return command(12, 16 + fields.sumOf { 2 + it.size } + 2 + 4 + 4 + 8 + 1 + 2 +
            providerId.size + 16 + 8 + 2) {
            putId(business)
            fields.forEach { putField(it) }
            put(mask).put(1).putInt(MAXIMUM_MESSAGE).putInt(0).putLong(0)
            put(1).putField(providerId)
            putId(UUID.randomUUID()).putLong(1).putShort(0)
        }
    }

    fun send(alias: Int, business: UUID, payload: ByteArray): ByteArray {
        require(payload.size <= MAXIMUM_MESSAGE) { "Audio message exceeds native Channel limit" }
        return command(4, 28 + payload.size) { putInt(alias).putId(business).putInt(0).putInt(payload.size).put(payload) }
    }

    fun close(alias: Int, business: UUID): ByteArray =
        command(6, 24) { putInt(alias).putId(business).put(2).put(0).putShort(0) }

    fun update(alias: Int, business: UUID, properties: ChannelProperties): ByteArray {
        val snapshot = ProtocolHostChannelProperties.encode(properties)
        return command(17, 22 + snapshot.size) { putInt(alias).putId(business).putField(snapshot) }
    }

    fun reject(output: ByteArray): ByteArray {
        val body = read(5, output)
        val request = body.long
        val alias = body.int
        val length = body.short.toInt() and 0xffff
        if (request == 0L || alias == 0 || body.remaining() != length || length < 28 ||
            body.long == 0L || body.int != alias) throw IOException("Invalid incoming Channel proposal")
        val open = ByteArray(16).also(body::get)
        return command(5, 89) { putLong(request).putInt(alias).put(open).put(ByteArray(59)).putShort(6) }
    }

    data class Phase(val alias: Int, val phase: Int, val reason: Int)
    fun phase(output: ByteArray): Phase {
        val body = read(8, output)
        if (body.remaining() != 7) throw IOException("Invalid Channel phase")
        return Phase(body.int, body.get().toInt(), body.short.toInt() and 0xffff)
    }

    data class Properties(val alias: Int, val revision: Long, val snapshot: ChannelProperties)
    fun properties(output: ByteArray): Properties {
        val body = read(11, output)
        if (body.remaining() < 15) throw IOException("Truncated Channel properties")
        val alias = body.int
        val source = body.get().toInt()
        val revision = body.long
        val size = body.short.toInt() and 0xffff
        if (alias == 0 || source != 1 - direction || revision == 0L || size != body.remaining())
            throw IOException("Invalid Channel properties")
        return Properties(alias, revision, ProtocolHostChannelProperties.decode(ByteArray(size).also(body::get)))
    }

    fun read(opcode: Int, output: ByteArray): ByteBuffer {
        if (output.size < 32) throw IOException("Truncated Channel output")
        val envelope = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (envelope.short.toInt() != 1 || (envelope.short.toInt() and 0xffff) != opcode ||
            !output.copyOfRange(12, 28).contentEquals(instance) || envelope.getInt(28) != output.size - 32)
            throw IOException("Invalid Channel output scope")
        return envelope.position(32).slice().order(ByteOrder.LITTLE_ENDIAN)
    }

    private fun command(opcode: Int, size: Int, write: ByteBuffer.() -> Unit): ByteArray =
        io.command(opcode, ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN).apply {
            write()
            check(!hasRemaining()) { "Incomplete Channel command" }
        }.array())

    private fun ByteBuffer.putId(id: UUID): ByteBuffer = order(ByteOrder.BIG_ENDIAN)
        .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).order(ByteOrder.LITTLE_ENDIAN)

    private fun ByteBuffer.putField(bytes: ByteArray): ByteBuffer =
        putShort(bytes.size.toShort()).put(bytes)

    companion object { const val MAXIMUM_MESSAGE = 4096 }
}
