package com.modi.connect.protocoladapter

import com.modi.connect.core.protocols.ProtocolSessionPhase
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import org.junit.Assert.assertEquals
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ProtocolHostSessionStateTest {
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
    }

    private fun buffer(size: Int) = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)
}
