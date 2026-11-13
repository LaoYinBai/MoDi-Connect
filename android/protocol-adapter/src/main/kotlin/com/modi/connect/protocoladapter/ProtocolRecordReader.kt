package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportDeliveryMode
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import java.io.EOFException
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean

internal enum class ProtocolRecordStatus { Invalid, NeedMore, Complete }
internal data class ProtocolRecordHint(val status: ProtocolRecordStatus, val bytes: Int)

/** One physical reader owns the buffer. The selected protocol binary interprets record bytes. */
internal class ProtocolRecordReader(
    private val mode: TransportDeliveryMode,
    private val limit: Int,
    private val inspect: (bytes: ByteArray, count: Int, stream: Boolean) -> ProtocolRecordHint,
) {
    private val started = AtomicBoolean()
    init { require(limit > 0) }

    fun read(source: Flow<ByteArray>): Flow<ByteArray> = flow {
        check(started.compareAndSet(false, true)) { "Physical protocol reader already started" }
        if (mode == TransportDeliveryMode.Message) {
            source.collect { datagram ->
                currentCoroutineContext().ensureActive()
                if (datagram.size in 1..limit &&
                    inspect(datagram, datagram.size, false) == ProtocolRecordHint(ProtocolRecordStatus.Complete, datagram.size)
                ) emit(datagram.copyOf())
            }
            return@flow
        }
        val pending = ByteArray(limit)
        var used = 0
        source.collect { input ->
            var offset = 0
            while (offset < input.size) {
                currentCoroutineContext().ensureActive()
                val count = minOf(limit - used, input.size - offset)
                input.copyInto(pending, used, offset, offset + count)
                offset += count
                used += count
                while (used != 0) {
                    val hint = inspect(pending, used, true)
                    if (hint.status == ProtocolRecordStatus.NeedMore && used < limit &&
                        (hint.bytes == 0 || hint.bytes > used && hint.bytes <= limit)
                    ) break
                    if (hint.status != ProtocolRecordStatus.Complete || hint.bytes !in 1..used)
                        throw IOException("Invalid or oversized protocol stream record")
                    val record = pending.copyOfRange(0, hint.bytes)
                    pending.copyInto(pending, 0, hint.bytes, used)
                    used -= hint.bytes
                    emit(record)
                }
            }
        }
        if (used != 0) throw EOFException("Incomplete protocol record at end of stream")
    }

    /** Established routes only. A provisional attempt needs an explicit local grant. */
    fun <T : Any> route(source: Flow<ByteArray>, routes: ProtocolRecordRoutes<T>,
        context: (ByteArray) -> ByteArray): Flow<Pair<T, ByteArray>> = flow {
        read(source).collect { record ->
            routes.find(context(record))?.let { owner -> emit(owner to record) }
        }
    }
}
