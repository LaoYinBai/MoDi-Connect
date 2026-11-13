package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportDeliveryMode
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.EOFException
import java.io.IOException

class ProtocolRecordReaderTest {
    @Test fun byteStreamDoesNotAssumeOneRecordPerPhysicalRead() = runBlocking {
        val first = byteArrayOf(3, 7, 7)
        val second = byteArrayOf(5, 9, 9, 9, 9)
        var reads = 0
        val source = flow {
            reads++
            emit(first.copyOfRange(0, 1))
            emit(first.copyOfRange(1, 3) + second.copyOfRange(0, 2))
            emit(second.copyOfRange(2, 5))
        }
        val reader = ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, ::inspect)
        val records = reader.read(source).toList()
        assertEquals(2, records.size)
        assertArrayEquals(first, records[0])
        assertArrayEquals(second, records[1])
        assertEquals(1, reads)
        assertTrue(runCatching { reader.read(source).toList() }.exceptionOrNull() is IllegalStateException)
    }

    @Test fun invalidDatagramAndIncompleteStreamDoNotYieldPartialRecords() = runBlocking {
        val datagram = ProtocolRecordReader(TransportDeliveryMode.Message, 8, ::inspect)
        assertTrue(datagram.read(flowOf(byteArrayOf(3, 7, 7, 3, 8, 8))).toList().isEmpty())
        val bad = ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, ::inspect)
        assertTrue(runCatching { bad.read(flowOf(byteArrayOf(9))).toList() }.exceptionOrNull() is IOException)
        val truncated = ProtocolRecordReader(TransportDeliveryMode.ByteStream, 8, ::inspect)
        assertTrue(runCatching { truncated.read(flowOf(byteArrayOf(5, 2))).toList() }.exceptionOrNull() is EOFException)
    }

    // This fixture framing deliberately differs from the actual binary's record format.
    private fun inspect(bytes: ByteArray, count: Int, stream: Boolean): ProtocolRecordHint {
        if (count == 0) return ProtocolRecordHint(ProtocolRecordStatus.NeedMore, 0)
        val length = bytes[0].toInt()
        if (stream && count < length) return ProtocolRecordHint(ProtocolRecordStatus.NeedMore, length)
        if (if (stream) count >= length else count == length)
            return ProtocolRecordHint(ProtocolRecordStatus.Complete, length)
        return ProtocolRecordHint(ProtocolRecordStatus.Invalid, 0)
    }
}
