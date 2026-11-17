package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Local consent input to an exact native request. Native verifies the protected peer response. */
internal class ProtocolHostConfirmation(private val io: ProtocolHostIo) {
    class Request internal constructor(internal val owner: ProtocolHostConfirmation, internal val operation: Long,
        val deadlineUs: Long, val digits: Triple<Int, Int, Int>, val peer: PeerId)

    fun read(output: ByteArray): Request {
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size != 86 || bytes.getShort(0).toInt() != 1 || bytes.getShort(2).toInt() != 4 ||
            !io.owns(output.copyOfRange(12, 28)) || bytes.getInt(28) != 54
        ) throw IOException("Invalid native confirmation request")
        val op = bytes.getLong(32)
        val deadline = bytes.getLong(40)
        val digits = Triple(bytes.getShort(48).toInt(), bytes.getShort(50).toInt(), bytes.getShort(52).toInt())
        val peer = output.copyOfRange(54, 86)
        if (op == 0L || deadline == 0L || digits.first !in 1000..9191 || digits.second !in 1000..9191 ||
            digits.third !in 1000..9191 || peer.all { it == 0.toByte() }
        ) throw IOException("Invalid native confirmation scope")
        return Request(this, op, deadline, digits, peer.toProtocolPeerId())
    }

    fun respond(request: Request, accepted: Boolean, now: Long): ByteArray {
        require(request.owner === this) { "Foreign native confirmation" }
        val allow = accepted && java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0
        return io.command(10, ByteBuffer.allocate(9).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(request.operation).put(if (allow) 1 else 0).array())
    }
}
