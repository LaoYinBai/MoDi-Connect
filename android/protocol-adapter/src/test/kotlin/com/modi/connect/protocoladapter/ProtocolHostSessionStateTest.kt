package com.modi.connect.protocoladapter

import com.modi.connect.core.protocols.ProtocolSessionPhase
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.launch
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import org.junit.Assert.assertEquals
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ProtocolHostSessionStateTest {
    @Test fun nativeStopDiscardsUnsubmittedMaintenanceAndDrainsCompletion() = kotlinx.coroutines.runBlocking {
        val instance = ByteArray(16) { 5 }
        val io = ProtocolHostIo(instance, 1, 2, { error("Unexpected send") }, {})
        val signer = ProtocolHostSignature(io, instance, byteArrayOf(1)) { error("Unexpected sign") }
        val output = ArrayDeque<ByteArray>()
        var maintenance = 0
        var submitted = 0
        var stopped = false
        var completed = false
        val driver = ProtocolHostDriver(io, signer, output::removeFirstOrNull, { command, _ ->
            submitted++
            val opcode = ByteBuffer.wrap(command).order(ByteOrder.LITTLE_ENDIAN).getShort(2).toInt()
            assertEquals(if (stopped) 11 else 21, opcode)
            if (stopped) 0 else 5
        }, { 12 }, beforePoll = {
            maintenance++
            ProtocolHostReceipt(io.command(21, ByteArray(0))) { error("Unsubmitted maintenance committed") }
        }) { _, _, _ ->
            ProtocolHostReceipt(io.command(11, ByteArray(0))) { completed = true }
        }
        assertTrue(driver.drain(1))
        driver.requestStop {
            stopped = true
            output.add(io.command(7, ByteArray(0)))
        }
        assertEquals(false, driver.drain(2))
        assertTrue(completed)
        assertEquals(1, maintenance)
        assertEquals(2, submitted)
        driver.close()
    }

    @Test fun cancelledPairingAuthorityCannotResumeAfterBackpressure() = kotlinx.coroutines.runBlocking {
        for (opcode in listOf(3, 4, 14)) {
            val instance = ByteArray(16) { 5 }
            val io = ProtocolHostIo(instance, 1, 2, { error("Unexpected send") }, {})
            val signer = ProtocolHostSignature(io, instance, byteArrayOf(1)) { error("Unexpected sign") }
            val output = ArrayDeque(listOf(io.command(opcode, ByteArray(0))))
            var submitted = 0
            var applied = 0
            val driver = ProtocolHostDriver(io, signer, output::removeFirstOrNull,
                { _, _ -> if (++submitted == 1) 5 else 0 }, { 12 }) { _, _, _ ->
                ProtocolHostReceipt(io.command(10, ByteArray(0))) { applied++ }
            }
            val queued = CompletableDeferred<Boolean>()
            val attempt = launch {
                queued.complete(driver.drain(1))
                awaitCancellation()
            }
            assertTrue(queued.await())
            attempt.cancelAndJoin()
            val rejected = try {
                driver.drain(1)
                false
            } catch (_: kotlinx.coroutines.CancellationException) {
                true
            }
            assertTrue(rejected)
            assertEquals(1, submitted)
            assertEquals(0, applied)
            assertEquals(false, driver.drain(1))
            driver.close()
        }
    }

    @Test fun pakeVerifierSetupKeepsOneReservedReceiptAcrossBackpressureThenWipesIt() = kotlinx.coroutines.runBlocking {
        val instance = ByteArray(16) { 5 }
        val io = ProtocolHostIo(instance, 1, 2, { error("Unexpected send") }, {})
        val parameters = ByteArray(46).apply { fill(8, 0, 16) }
        val material = ByteArray(97) { 7 }
        assertEquals("ProtocolHostReceipt", ProtocolHostReceipt(material, sensitive = true).toString())
        val request = io.command(14, buffer(114).putLong(21).put(3).put(1)
            .put(ByteArray(32) { 2 }).put(ByteArray(16) { 8 }).put(ByteArray(32) { 4 }).put(ByteArray(16) { 5 })
            .putLong(30).array())
        var reservations = 0
        val verifier = ProtocolHostPakeVerifier(io, parameters) { scope, digest, use ->
            reservations++
            assertEquals("08".repeat(16), scope.registrationId)
            assertEquals(java.util.HexFormat.of().formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(parameters)), digest)
            use(material)
            true
        }
        assertEquals(43, verifier.complete(request, 30).command.size)
        assertEquals(0, reservations)
        val queue = ArrayDeque(listOf(request))
        val signer = ProtocolHostSignature(io, instance, byteArrayOf(1)) { error("Unexpected sign") }
        var submissions = 0
        var borrowed = ByteArray(0)
        val driver = ProtocolHostDriver(io, signer, { queue.removeFirstOrNull() }, { command, _ ->
            borrowed = command
            val frame = ByteBuffer.wrap(command).order(ByteOrder.LITTLE_ENDIAN)
            assertEquals(19, frame.getShort(2).toInt())
            assertEquals(21L, frame.getLong(32))
            assertArrayEquals(byteArrayOf(3, 148.toByte(), 0, 2, 46, 0), command.copyOfRange(40, 46))
            assertArrayEquals(material, command.copyOfRange(command.size - material.size, command.size))
            if (++submissions == 1) 5 else 0
        }, { 29 }, pakeVerifier = verifier) { _, _, _ -> error("Unexpected host callback") }
        try {
            assertTrue(driver.drain(4))
            assertEquals(1, reservations)
            assertTrue(7.toByte() in borrowed)
            assertEquals(false, driver.drain(4))
            assertEquals(2, submissions)
            assertEquals(1, reservations)
            assertTrue(borrowed.all { it == 0.toByte() })
        } finally { driver.close() }
        val abandoned = ArrayDeque(listOf(request))
        val stopped = ProtocolHostDriver(io, signer, { abandoned.removeFirstOrNull() }, { command, _ ->
            borrowed = command
            5
        }, { 29 }, pakeVerifier = verifier) { _, _, _ -> error("Unexpected host callback") }
        assertTrue(stopped.drain(1))
        assertTrue(7.toByte() in borrowed)
        stopped.close()
        assertTrue(borrowed.all { it == 0.toByte() })
        assertTrue(runCatching { stopped.drain(1) }.exceptionOrNull() is IllegalStateException)
    }

    @Test fun qrConsumptionReceiptRunsOnlyForTheExactActiveNativeOwner() = kotlinx.coroutines.runBlocking {
        val instance = ByteArray(16) { 5 }
        val io = ProtocolHostIo(instance, 1, 2, { error("Unexpected send") }, {})
        val output = io.command(14, buffer(114).putLong(11).put(1).put(2)
            .put(ByteArray(32) { 2 }).put(ByteArray(16) { 3 }).put(ByteArray(32) { 4 }).put(ByteArray(16) { 5 })
            .putLong(30).array())
        var calls = 0
        val consent = ProtocolHostQrPairing(io, "03".repeat(16), null, { ByteArray(135) }) { proposal ->
            calls++
            assertEquals("02".repeat(32), proposal.peer.value)
            assertEquals("03".repeat(16), proposal.registrationId)
            assertEquals("04".repeat(32), proposal.bindingDigest)
            assertEquals("05".repeat(16), proposal.attempt)
            true
        }
        assertEquals(0, consent.complete(output, 30).command[43].toInt())
        assertEquals(0, consent.complete(output, 29).command[43].toInt())
        assertEquals(0, calls)
        val foreign = output.copyOf().apply { this[12] = 99 }
        assertTrue(runCatching { consent.complete(foreign, 29) }.exceptionOrNull() is IOException)
        val fetch = output.copyOf().apply {
            this[41] = 1
            ByteBuffer.wrap(this).order(ByteOrder.LITTLE_ENDIAN).putLong(32, 10)
        }
        val fetchReceipt = consent.complete(fetch, 29)
        assertTrue(fetchReceipt.sensitive)
        assertEquals(0, consent.complete(output, 29).command[43].toInt())
        fetchReceipt.accepted!!.invoke()
        fetchReceipt.clearSensitiveCommand()
        val foreignAttempt = output.copyOf().apply { this[122] = 99 }
        assertEquals(0, consent.complete(foreignAttempt, 29).command[43].toInt())
        val queue = ArrayDeque(listOf(output))
        val signer = ProtocolHostSignature(io, instance, byteArrayOf(1)) { error("Unexpected sign") }
        val driver = ProtocolHostDriver(io, signer, { queue.removeFirstOrNull() }, { command, _ ->
            val input = ByteBuffer.wrap(command).order(ByteOrder.LITTLE_ENDIAN)
            assertEquals(19, input.getShort(2).toInt())
            assertEquals(11L, input.getLong(32))
            assertArrayEquals(byteArrayOf(1, 1, 0, 1), command.copyOfRange(40, command.size))
            0
        }, { 29 }, qrPairing = consent) { _, _, _ -> error("Unexpected host callback") }
        assertEquals(false, driver.drain(4))
        assertEquals(0, consent.complete(output, 29).command[43].toInt())
        assertEquals(1, calls)
    }

    @Test fun recoveryRequiresAcceptedCycleAndPreservesNativeCompletionTime() {
        val instance = ByteArray(16) { 5 }
        val io = ProtocolHostIo(instance, 1, 2, { error("Unexpected send") }, {})
        val state = ProtocolHostSessionState(instance)
        val cycle = ByteArray(16) { 6 }
        val completion = buffer(33).put(2).put(cycle).putLong(1).putLong(31).array()
        fun phase(code: Byte) = state.observe(io.command(7, byteArrayOf(code, 0, 0)))

        phase(5)
        val admission = ProtocolHostAdmission(io, instance)
        val grant = ProtocolHostGrant(instance, 1, -1, ByteArray(32))
        state.acceptHostCommit(ProtocolHostAdmission.Request(admission, 1, ByteArray(16) { 9 },
            ByteArray(32) { 2 }, 1, ByteArray(32) { 3 }, 2, 1, ByteArray(32), ByteArray(32), 90, grant))
        phase(6)
        assertThrows(IOException::class.java) { state.observe(io.command(17, completion), 50) }

        phase(7)
        val evidence = mutableListOf<Pair<Long, Long>>()
        val recovery = state.prepareFreshRecovery(io, cycle, 30, emptyList()) { generation, time -> evidence += generation to time }
        assertArrayEquals(ByteArray(32) { 3 }, recovery.command.copyOfRange(113, 145))
        checkNotNull(recovery.accepted).invoke()
        phase(6)
        val path = buffer(45).putInt(2).put(ByteArray(16) { 3 }).put(ByteArray(16) { 4 }).putLong(2).put(4).array()
        state.observe(io.command(16, path))
        assertEquals(ProtocolSessionPhase.Recovering, state.phase)
        completion[1] = 7
        assertThrows(IOException::class.java) { state.observe(io.command(17, completion), 50) }
        completion[1] = 6
        assertThrows(IOException::class.java) { state.observe(io.command(17, completion), 30) }
        assertTrue(evidence.isEmpty())
        state.observe(io.command(17, completion), 50)
        assertEquals(listOf(1L to 31L), evidence)
        assertEquals(ProtocolSessionPhase.Authenticated, state.phase)
        assertThrows(IOException::class.java) { state.observe(io.command(17, completion), 51) }

        phase(7)
        state.trackAcceptedRecovery(2, cycle, 60) { _, _ -> error("Late evidence") }
        assertTrue(state.withdraw(instance, 1))
        state.observe(io.command(17, completion), 61)
        assertEquals(ProtocolSessionPhase.Revoked, state.phase)
        phase(9)
        assertEquals(ProtocolSessionPhase.Failed, state.phase)
        assertEquals(null, state.verifiedPeer())
        phase(10)
        assertEquals(ProtocolSessionPhase.Closed, state.phase)
    }

    private fun buffer(size: Int) = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)
}
