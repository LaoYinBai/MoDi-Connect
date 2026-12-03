package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.ChannelProperty
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal object ProtocolHostChannelProperties {
    const val MAXIMUM_BYTES = 4096

    fun encode(properties: ChannelProperties): ByteArray {
        if (properties.values.isEmpty()) return byteArrayOf()
        val fields = properties.values.map { item ->
            item.name.encodeToByteArray(throwOnInvalidSequence = true) to
                item.value.encodeToByteArray(throwOnInvalidSequence = true)
        }
        val size = Short.SIZE_BYTES + fields.sumOf { (name, value) -> 2 * Short.SIZE_BYTES + name.size + value.size }
        require(size <= MAXIMUM_BYTES) { "Channel properties exceed the native limit" }
        return ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN).apply {
            putShort(fields.size.toShort())
            for ((name, value) in fields) {
                putShort(name.size.toShort()).put(name)
                putShort(value.size.toShort()).put(value)
            }
        }.array()
    }

    fun decode(snapshot: ByteArray): ChannelProperties {
        if (snapshot.isEmpty()) return ChannelProperties(emptyList())
        require(snapshot.size in Short.SIZE_BYTES..MAXIMUM_BYTES) { "Invalid Channel properties size" }
        val reader = ByteBuffer.wrap(snapshot).order(ByteOrder.LITTLE_ENDIAN)
        val count = reader.short.toInt() and 0xffff
        require(count in 1..64) { "Invalid Channel property count" }
        var previous: String? = null
        val values = List(count) {
            val name = readField(reader)
            require(previous?.let { it < name } != false) { "Channel properties are out of order" }
            previous = name
            ChannelProperty(name, readField(reader))
        }
        require(!reader.hasRemaining()) { "Trailing Channel property data" }
        return ChannelProperties(values)
    }

    private fun readField(reader: ByteBuffer): String {
        require(reader.remaining() >= Short.SIZE_BYTES) { "Truncated Channel property" }
        val size = reader.short.toInt() and 0xffff
        require(reader.remaining() >= size) { "Truncated Channel property value" }
        return ByteArray(size).also(reader::get).decodeToString(throwOnInvalidSequence = true)
    }
}
