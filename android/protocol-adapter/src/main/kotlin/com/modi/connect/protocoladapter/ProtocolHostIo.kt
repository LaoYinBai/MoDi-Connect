package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportSendReceipt
import com.modi.connect.core.transports.TransportDeliveryMode
import com.modi.connect.core.transports.TransportProviderDescriptor
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.atomic.AtomicLong
import java.util.UUID

/** Exact usage I/O receipts, never proof of peer delivery. */
internal class ProtocolHostIo(
    instance: ByteArray,
    private val alias: Int,
    private val generation: Long,
    private val send: suspend (ByteArray) -> TransportSendReceipt,
    private val release: suspend () -> Unit,
) {
    private val owner = instance.copyOf()
    private val next = AtomicLong()
    private val releaseGate = Mutex()
    private var released = false

    init { require(instance.size == 16 && alias != 0 && generation != 0L) }

    fun owns(instance: ByteArray) = instance.contentEquals(owner)

    fun command(opcode: Int, body: ByteArray): ByteArray =
        buffer(Math.addExact(32, body.size)).apply {
            putShort(1)
            putShort(opcode.toShort())
            putLong(next.incrementAndGet().also { check(it > 0) })
            put(owner)
            putInt(body.size)
            put(body)
        }.array()

    fun addPath(usage: ByteArray, connection: UUID, descriptor: TransportProviderDescriptor,
        endpoint: ByteArray, grant: ByteArray, grantVersion: Long, probeSeedBytes: Int = 0): ByteArray {
        val provider = descriptor.id.value.encodeToByteArray()
        val recordBytes = minOf(descriptor.maximumSendBytes, 65_575)
        require(usage.size == 16 && usage.any { it != 0.toByte() } && connection != UUID(0, 0) &&
            provider.size in 1..128 && recordBytes >= 296 && endpoint.size in 1..4096 &&
            grant.size == 16 && grant.any { it != 0.toByte() } && grantVersion != 0L)
        val connectionBytes = ByteBuffer.allocate(16).putLong(connection.mostSignificantBits)
            .putLong(connection.leastSignificantBits).array()
        val body = buffer(78 + provider.size + endpoint.size)
        body.put(usage).putLong(generation).put(connectionBytes).putShort(provider.size.toShort()).put(provider)
            .put(if (descriptor.deliveryMode == TransportDeliveryMode.Message) 0 else 1)
            .putInt(recordBytes).put(3).putShort(endpoint.size.toShort()).put(endpoint)
            .put(grant).putLong(grantVersion).putInt(probeSeedBytes)
        return command(2, body.array().copyOf(body.position()))
    }

    fun receive(record: ByteArray): ByteArray {
        require(record.size in 40..65_575)
        return command(1, buffer(16 + record.size).putInt(alias).putLong(generation)
            .putInt(record.size).put(record).array())
    }

    suspend fun complete(output: ByteArray): ByteArray {
        if (output.size < 52) throw IOException("Truncated native I/O output")
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (bytes.getShort(0).toInt() != 1 || !output.copyOfRange(12, 28).contentEquals(owner) ||
            bytes.getInt(28) != output.size - 32 || bytes.getInt(40) != alias || bytes.getLong(44) != generation
        ) throw IOException("Native I/O output belongs to another usage")
        val operation = bytes.getLong(32)
        if (operation == 0L) throw IOException("Missing native I/O operation")
        val opcode = bytes.getShort(2).toInt()
        if (opcode == 9 && output.size == 52) {
            val result = withContext(NonCancellable) {
                releaseGate.withLock {
                    if (released) 0 else try {
                        release()
                        released = true
                        0
                    } catch (_: Exception) { 1 }
                }
            }
            return command(16, buffer(17).putLong(operation).put(result.toByte()).putLong(generation).array())
        }
        if (opcode != 1 || output.size <= 56 || bytes.getInt(52) != output.size - 56)
            throw IOException("Invalid native transmit output")
        val payload = output.copyOfRange(56, output.size)
        var accepted = 0
        val outcome = try {
            val receipt = send(payload)
            if (receipt.bytesTransferred <= payload.size) accepted = receipt.bytesTransferred
            if (accepted == payload.size) 0 else 1
        } catch (_: CancellationException) { 2 }
        catch (_: Exception) { 1 }
        return command(11, buffer(21).putLong(operation).putLong(generation).put(outcome.toByte()).putInt(accepted).array())
    }

    private fun buffer(bytes: Int): ByteBuffer = ByteBuffer.allocate(bytes).order(ByteOrder.LITTLE_ENDIAN)
}
