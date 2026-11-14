package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelMessage
import com.modi.connect.core.channels.ChannelSequence
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Converts the exact bounded native delivery to a managed snapshot and a scoped release. */
internal class ProtocolHostMessage(
    private val io: ProtocolHostIo,
    instance: ByteArray,
    private val channel: Int,
    business: ByteArray,
    private val direction: Int,
    private val maxPayload: Int,
) {
    private val instance = instance.copyOf()
    private val business = business.copyOf()
    init {
        require(instance.size == 16 && business.size == 16 && channel != 0 && direction in 0..1 &&
            instance.any { it != 0.toByte() } && business.any { it != 0.toByte() } && maxPayload >= 0)
    }

    class Delivery internal constructor(internal val owner: ProtocolHostMessage, internal val lease: Long,
        val message: ChannelMessage)

    fun read(output: ByteArray): Delivery {
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size < 73 || bytes.getShort(0).toInt() != 1 || bytes.getShort(2).toInt() != 6 ||
            !instance.contentEquals(output.copyOfRange(12, 28)) || bytes.getInt(28) != output.size - 32 ||
            bytes.getInt(40) != channel || !business.contentEquals(output.copyOfRange(44, 60)) ||
            output[60].toInt() != direction
        ) throw IOException("Invalid native message scope")
        val lease = bytes.getLong(32)
        val number = bytes.getLong(61).toULong()
        val size = bytes.getInt(69)
        if (lease == 0L || number == 0uL || size !in 0..maxPayload || size != output.size - 73)
            throw IOException("Invalid native message delivery")
        return Delivery(this, lease, ChannelMessage(output.copyOfRange(73, output.size), ChannelSequence.from(number, 64)))
    }

    fun release(delivery: Delivery): ByteArray {
        require(delivery.owner === this) { "Foreign message delivery" }
        return io.command(7, ByteBuffer.allocate(24).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(delivery.lease).put(business).array())
    }
}
