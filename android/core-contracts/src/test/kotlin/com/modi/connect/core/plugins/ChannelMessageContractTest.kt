package com.modi.connect.core.plugins

import com.modi.connect.core.channels.*
import org.junit.Assert.*
import org.junit.Test
import java.io.File

class ChannelMessageContractTest {
    @Test fun `sequence width follows the same cross platform vectors`() {
        val root = generateSequence(File(System.getProperty("user.dir"))) { it.parentFile }.first { File(it, "version.json").isFile }
        File(root, "scripts/architecture/nextcore2-channel-sequence-vectors.tsv").readLines().drop(1).forEach { line ->
            val columns = line.split('\t'); val value = columns[0].toULong(); val bits = columns[1].toInt()
            if (columns[2].toBoolean()) { val sequence = ChannelSequence.from(value, bits); assertEquals(value, sequence.value); assertEquals(bits, sequence.bitWidth) }
            else assertTrue(runCatching { ChannelSequence.from(value, bits) }.exceptionOrNull() is IllegalArgumentException)
        }
    }
    @Test fun `payload is isolated and absence of sequence stays explicit`() {
        val bytes = byteArrayOf(1, 2, 3); val message = ChannelMessage(bytes)
        bytes[0] = 9; val read = message.payload; read[0] = 8
        assertArrayEquals(byteArrayOf(1, 2, 3), message.payload); assertNull(message.sequence)
        assertTrue(IChannelLease::class.java.isAssignableFrom(IChannelMessageLease::class.java))
    }
}
