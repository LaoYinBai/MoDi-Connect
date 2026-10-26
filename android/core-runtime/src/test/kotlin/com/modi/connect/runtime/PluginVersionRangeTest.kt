package com.modi.connect.runtime

import java.io.File
import org.junit.Assert.*
import org.junit.Test

class PluginVersionRangeTest {
    @Test fun `mature range solver matches shared platform vectors`() {
        val source = generateSequence(File(System.getProperty("user.dir"))) { it.parentFile }
            .map { File(it, "scripts/architecture/nextcore2-version-range-vectors.tsv") }.first { it.isFile }
        val lines = source.readLines().filter { it.isNotEmpty() && !it.startsWith('#') }
        assertEquals(35, lines.size)
        for (line in lines) {
            val fields = line.split('\t')
            assertEquals(line, fields[2].toBooleanStrict(), PluginVersionRange.matches(fields[0], fields[1]))
        }
        assertFalse(PluginVersionRange.matches("", "1.2.3"))
        assertFalse(PluginVersionRange.matches("*", "1.2.3\n"))
        for (invalid in listOf("not-a-range", ">=not-a-version", "1.2.3 garbage", "^1.0.0 || garbage")) {
            assertFalse(invalid, PluginVersionRange.isValidRange(invalid))
            assertFalse(invalid, PluginVersionRange.matches(invalid, "1.2.3"))
        }
    }
}
