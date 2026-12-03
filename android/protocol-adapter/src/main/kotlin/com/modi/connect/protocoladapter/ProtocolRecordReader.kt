package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportDeliveryMode
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.FlowCollector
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
    private val reading = AtomicBoolean()
    private var ended = false
    private var pending: ByteArray? = null
    private var used = 0
    private var remaining: ByteArray? = null
    private var offset = 0
    init { require(limit > 0) }

    /** Resume with this reader once the provisional source has stopped collecting. */
    fun read(source: Flow<ByteArray>, endsConnection: Boolean = true): Flow<ByteArray> = flow {
        check(reading.compareAndSet(false, true)) { "Physical protocol reader already started" }
        try {
            check(!ended) { "Physical protocol reader already ended" }
            if (mode == TransportDeliveryMode.Message) {
                source.collect { datagram ->
                    currentCoroutineContext().ensureActive()
                    if (datagram.size in 1..limit &&
                        inspect(datagram, datagram.size, false) == ProtocolRecordHint(ProtocolRecordStatus.Complete, datagram.size)
                    ) emit(datagram.copyOf())
                }
                return@flow
            }

            val buffer = pending ?: ByteArray(limit).also { pending = it }
            drain(buffer)
            source.collect { input ->
                // The transport gives this collector ownership of each emitted array.
                remaining = input
                offset = 0
                drain(buffer)
            }
            if (endsConnection && used != 0) throw EOFException("Incomplete protocol record at end of stream")
        } finally {
            if (endsConnection || ended) {
                ended = true
                pending = null
                remaining = null
            }
            reading.set(false)
        }
    }

    private suspend fun FlowCollector<ByteArray>.drain(buffer: ByteArray) {
        while (used != 0 || remaining != null) {
            currentCoroutineContext().ensureActive()
            remaining?.let { input ->
                val count = minOf(limit - used, input.size - offset)
                input.copyInto(buffer, used, offset, offset + count)
                offset += count
                used += count
                if (offset == input.size) remaining = null
            }
            if (used == 0) break

            val hint = inspect(buffer, used, true)
            if (hint.status == ProtocolRecordStatus.NeedMore && used < limit &&
                (hint.bytes == 0 || hint.bytes > used && hint.bytes <= limit)
            ) break
            if (hint.status != ProtocolRecordStatus.Complete || hint.bytes !in 1..used) {
                ended = true
                throw IOException("Invalid or oversized protocol stream record")
            }
            val record = buffer.copyOfRange(0, hint.bytes)
            buffer.copyInto(buffer, 0, hint.bytes, used)
            used -= hint.bytes
            emit(record)
        }
    }

    /** Established routes only. A provisional attempt needs an explicit local grant. */
    fun <T : Any> route(source: Flow<ByteArray>, routes: ProtocolRecordRoutes<T>,
        context: (ByteArray) -> ByteArray): Flow<Pair<T, ByteArray>> = flow {
        read(source).collect { record ->
            routes.find(context(record))?.let { owner -> emit(owner to record) }
        }
    }
}
