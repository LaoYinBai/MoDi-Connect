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
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature

class CandidateRecordReaderTest {
    private fun vector(name: String): ByteArray =
        HexFormat.of().parseHex(checkNotNull(System.getProperty("modi.protocol.candidate.$name")))

    @Test fun twoNativeCandidatesUseHostSignaturesWithoutImplicitAdmission() = runBlocking {
        handshake(accept = false)
    }

    @Test fun nativeReadyRequiresEvaluationAndTheExactCommitOnBothHosts() = runBlocking {
        handshake(accept = true)
    }

    private suspend fun handshake(accept: Boolean) {
        class Peer(val id: Byte, val role: Byte) {
            val pair = KeyPairGenerator.getInstance("Ed25519").generateKeyPair()
            val keyReference = byteArrayOf(id, 1)
            val public = pair.public.encoded.takeLast(32).toByteArray()
            val domain = "MoDi/peer-id/1".encodeToByteArray()
            val transcript = ByteBuffer.allocate(12 + domain.size + 2 + 32).order(ByteOrder.LITTLE_ENDIAN)
                .putInt(domain.size).put(domain).putInt(2).putShort(1).putInt(32).put(public).array()
            val identity = MessageDigest.getInstance("SHA-256").digest(transcript)
            val instance = ByteArray(16) { id }
            val incoming = ArrayDeque<ByteArray>()
            val outgoing = ArrayDeque<ByteArray>()
            var confirmations = 0
            var confirmationOperation = 0L
            var signed = 0
            var evaluation = 0
            var commits = 0
            var admitAllowed = false
            val io = ProtocolHostIo(instance, 1, 2, send = { bytes ->
                outgoing.add(bytes); TransportSendReceipt(bytes.size)
            }, release = {})
            val signer = ProtocolHostSignature(io, instance, keyReference) { bytes ->
                signed++
                Signature.getInstance("Ed25519").run { initSign(pair.private); update(bytes); sign() }
            }
            val native = ProtocolSession.create(ByteBuffer.allocate(256).order(ByteOrder.LITTLE_ENDIAN).apply {
                putShort(1); put(role); put(2); put(1); put(identity); put(0)
                put(ByteArray(16) { 9 }); put(instance)
                putShort(keyReference.size.toShort()); put(keyReference)
                putShort(32); put(public); putShort(0)
                put(instance); putLong(1); put(instance); putShort(0)
            }.let { it.array().copyOf(it.position()) })
            fun path(): ByteArray {
                val provider = "community.test".encodeToByteArray()
                val descriptor = ByteBuffer.allocate(96).order(ByteOrder.LITTLE_ENDIAN).apply {
                    put(instance); putLong(2); put(instance); putShort(provider.size.toShort()); put(provider)
                    put(0); putInt(1200); put(3); putShort(1); put(1); put(instance); putLong(1); putInt(0)
                }
                return io.command(2, descriptor.array().copyOf(descriptor.position()))
            }
            fun receive(bytes: ByteArray, now: Long): Int {
                val body = ByteBuffer.allocate(16 + bytes.size).order(ByteOrder.LITTLE_ENDIAN)
                    .putInt(1).putLong(2).putInt(bytes.size).put(bytes).array()
                return native.drive(io.command(1, body), now, 1).status
            }
            suspend fun outputs(now: Long) {
                for (step in 1..32) {
                    val output = native.tryPoll() ?: return
                    val receipt = when (output[2].toInt()) {
                        1, 9 -> io.complete(output)
                        2 -> signer.complete(output) { now }
                        4 -> {
                            confirmations++
                            confirmationOperation = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN).getLong(32)
                            continue
                        }
                        3 -> {
                            check(admitAllowed) { "Unconfirmed pairing entered admission" }
                            val event = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
                            val operation = event.getLong(32)
                            val kind = event.get(40).toInt()
                            val keySize = event.getShort(91).toInt()
                            assertEquals(32, keySize)
                            val proofAt = 127 + keySize
                            val grantAt = proofAt + 40
                            if (kind == 1) evaluation++ else {
                                assertEquals(2, kind)
                                assertEquals(1, evaluation)
                                assertArrayEquals(instance, output.copyOfRange(grantAt, grantAt + 16))
                                assertEquals(2L, event.getLong(grantAt + 16))
                                assertEquals(-1L, event.getLong(grantAt + 24))
                                commits++
                            }
                            val grant = ByteBuffer.allocate(106).order(ByteOrder.LITTLE_ENDIAN)
                                .putLong(operation).put(0).put(instance).putLong(2).put(1).putLong(-1)
                                .put(ByteArray(32) { 77 }).put(output.copyOfRange(proofAt, proofAt + 32)).array()
                            io.command(9, grant)
                        }
                        6 -> error("No Channel owns business data")
                        else -> continue
                    }
                    assertEquals(ProtocolSession.OK, native.drive(receipt, now, 1).status)
                }
                error("Unexpected unbounded outputs")
            }
        }
        val a = Peer(41, 0)
        val b = Peer(42, 1)
        for (peer in listOf(a, b)) assertEquals(ProtocolSession.OK, peer.native.drive(peer.path(), 0, 1).status)
        suspend fun turn(now: Long) {
            for ((peer, other) in listOf(a to b, b to a)) {
                assertEquals(ProtocolSession.OK, peer.native.drive(ByteArray(0), now, 1).status)
                while (peer.incoming.isNotEmpty()) {
                    val status = peer.receive(peer.incoming.first(), now)
                    if (status == 5) break
                    assertEquals(ProtocolSession.OK, status)
                    peer.incoming.removeFirst()
                }
                peer.outputs(now)
                while (peer.outgoing.isNotEmpty()) other.incoming.add(peer.outgoing.removeFirst())
            }
        }
        for (now in 1L..30L) {
            turn(now)
            if (a.confirmations == 1 && b.confirmations == 1) break
        }
        for (peer in listOf(a, b)) {
            assertEquals(1, peer.signed)
            assertEquals(1, peer.confirmations)
            assertEquals(4, peer.native.getSnapshot().phase)
            peer.admitAllowed = accept
            val answer = ByteBuffer.allocate(9).order(ByteOrder.LITTLE_ENDIAN)
                .putLong(peer.confirmationOperation).put(if (accept) 1 else 0).array()
            assertEquals(ProtocolSession.OK, peer.native.drive(peer.io.command(10, answer), 31, 1).status)
        }
        if (accept) {
            for (now in 32L..70L) {
                turn(now)
                if (a.native.getSnapshot().phase == 6 && b.native.getSnapshot().phase == 6) break
            }
            for (peer in listOf(a, b)) {
                assertEquals(1, peer.evaluation)
                assertEquals(1, peer.commits)
                assertEquals(6, peer.native.getSnapshot().phase)
            }
        }
        for (peer in listOf(a, b)) {
            peer.native.stop(71)
            peer.outputs(71)
            assertEquals(ProtocolSession.OK, peer.native.drive(ByteArray(0), 71, 1).status)
            peer.outputs(71)
            assertEquals(10, peer.native.getSnapshot().phase)
            peer.native.close()
        }
    }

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
