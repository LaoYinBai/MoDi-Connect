package com.modi.connect.core.plugins

import com.modi.connect.core.channels.*
import org.junit.Assert.*
import org.junit.Test

class ChannelPropertiesTest {
    @Test fun `properties are immutable bounded application data without wire or owner authority`() {
        val values = mutableListOf(ChannelProperty("audio.route", "2")); val snapshot = ChannelProperties(values)
        values.clear(); assertEquals("2", snapshot.values.single().value)
        assertTrue(runCatching { ChannelProperties(listOf(ChannelProperty("audio.route", "1"), ChannelProperty("audio.route", "2"))) }.isFailure)
        assertTrue(runCatching { ChannelProperties(listOf(ChannelProperty("../../outside", "x"))) }.isFailure)
        assertTrue(runCatching { ChannelProperties(listOf(ChannelProperty("audio.route", "x".repeat(2049)))) }.isFailure)
    }
}
