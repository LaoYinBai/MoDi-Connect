package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.transports.TransportDeliveryMode
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.util.HexFormat

class CandidateRecordReaderTest {
    @Test fun nativeInspectorFramesAndRoutesSharedRecords() = runBlocking {
        val hex = checkNotNull(System.getProperty("modi.protocol.candidate.recordHex"))
        val record = HexFormat.of().parseHex(hex)
        val hint = ProtocolSession.inspectRecord(record, false)
        assertEquals(ProtocolSession.OK, hint.status)
        assertEquals(4, hint.kind)
        val owner = Any()
        val routes = ProtocolRecordRoutes<Any>(2)
        routes.register(hint.contextAlias(), owner)
        val reader = ProtocolRecordReader(TransportDeliveryMode.ByteStream, record.size) { bytes, count, stream ->
            val inspected = ProtocolSession.inspectRecord(if (count == bytes.size) bytes else bytes.copyOf(count), stream)
            ProtocolRecordHint(when (inspected.status) {
                ProtocolSession.OK -> ProtocolRecordStatus.Complete
                ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
                else -> ProtocolRecordStatus.Invalid
            }, Math.toIntExact(inspected.bytes))
        }
        val records = reader.read(flowOf(record.copyOfRange(0, 11), record.copyOfRange(11, record.size) + record)).toList()
        assertEquals(2, records.size)
        records.forEach {
            assertArrayEquals(record, it)
            assertSame(owner, routes.find(ProtocolSession.inspectRecord(it, false).contextAlias()))
        }
    }
}
