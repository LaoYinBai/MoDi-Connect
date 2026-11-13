package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.transports.TransportDeliveryMode
import com.modi.connect.core.transports.TransportSendReceipt
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.util.HexFormat
import java.nio.ByteBuffer
import java.nio.ByteOrder

class CandidateRecordReaderTest {
    private fun vector(name: String): ByteArray =
        HexFormat.of().parseHex(checkNotNull(System.getProperty("modi.protocol.candidate.$name")))

    @Test fun nativeOwnerSettlesPartialWriteBeforeExactUsageRelease() = runBlocking {
        val config = vector("createHex").also { it[3] = 2 } // SAS, no invitation.
        var sends = 0
        var releases = 0
        val pump = ProtocolHostIo(vector("stopHex").copyOfRange(12, 28), 1, 2,
            send = { sends++; TransportSendReceipt(it.size - 1) }, release = { releases++ })
        val provider = "community.test".encodeToByteArray()
        val descriptor = ByteBuffer.allocate(80 + provider.size).order(ByteOrder.LITTLE_ENDIAN).apply {
            put(ByteArray(16) { 51 }); putLong(2); put(ByteArray(16) { 52 })
            putShort(provider.size.toShort()); put(provider)
            put(0); putInt(1200); put(3); putShort(1); put(1)
            put(ByteArray(16) { 53 }); putLong(1); putInt(0)
        }
        val session = ProtocolSession.create(config)
        assertEquals(ProtocolSession.OK, session.drive(pump.command(2, descriptor.array().copyOf(descriptor.position())), 0, 1).status)
        while (true) {
            val output = session.tryPoll() ?: break
            when (output[2].toInt()) {
                1 -> {
                    val receipt = pump.complete(output)
                    assertEquals(0, releases)
                    assertEquals(1, receipt[48].toInt())
                    assertEquals(ProtocolSession.OK, session.drive(receipt, 1, 1).status)
                }
                9 -> {
                    val receipt = pump.complete(output)
                    assertEquals(1, releases)
                    assertEquals(ProtocolSession.OK, session.drive(receipt, 1, 1).status)
                }
            }
        }
        assertEquals(1, sends)
        assertEquals(1, releases)
        assertEquals(10, session.getSnapshot().phase)
        session.close()
    }

    @Test fun nativeInspectorFramesAndRoutesSharedRecords() = runBlocking {
        val record = vector("framingRecordHex")
        val hint = ProtocolSession.inspectRecord(record, false)
        assertEquals(ProtocolSession.OK, hint.status)
        assertEquals(4, hint.kind)
        val owner = Any()
        val other = Any()
        val otherRecord = record.copyOf().also { it[8] = (it[8].toInt() xor 1).toByte() }
        val unrelated = record.copyOf().also { it[8] = (it[8].toInt() xor 2).toByte() }
        val routes = ProtocolRecordRoutes<Any>(2)
        routes.register(hint.contextAlias(), owner)
        routes.register(ProtocolSession.inspectRecord(otherRecord, false).contextAlias(), other)
        val reader = ProtocolRecordReader(TransportDeliveryMode.ByteStream, record.size) { bytes, count, stream ->
            val inspected = ProtocolSession.inspectRecord(if (count == bytes.size) bytes else bytes.copyOf(count), stream)
            ProtocolRecordHint(when (inspected.status) {
                ProtocolSession.OK -> ProtocolRecordStatus.Complete
                ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
                else -> ProtocolRecordStatus.Invalid
            }, Math.toIntExact(inspected.bytes))
        }
        val records = reader.route(flowOf(record.copyOfRange(0, 11),
            record.copyOfRange(11, record.size) + unrelated + otherRecord), routes) {
            ProtocolSession.inspectRecord(it, false).contextAlias()
        }.toList()
        assertEquals(2, records.size)
        assertArrayEquals(record, records[0].second)
        assertSame(owner, records[0].first)
        assertArrayEquals(otherRecord, records[1].second)
        assertSame(other, records[1].first)
    }
}
