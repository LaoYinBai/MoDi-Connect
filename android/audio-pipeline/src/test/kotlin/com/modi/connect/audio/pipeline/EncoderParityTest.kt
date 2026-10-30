package com.modi.connect.audio.pipeline

import com.modi.connect.audio.AudioConfig
import org.junit.Assert.*
import org.junit.Test
import kotlin.math.sin
import java.nio.ByteBuffer
import java.nio.ByteOrder

class EncoderParityTest {
    @Test fun `actual encoder bytes match existing defaults options and release behavior`() {
        for (legacyConfig in listOf(AudioConfig.DEFAULT, AudioConfig(bitrate = 64000, complexity = 5, useFec = false, packetLossPercent = 0, useConstrainedVbr = false))) {
            val legacy = com.modi.connect.audio.AudioEncoder(legacyConfig)
            val candidate = AudioEncoder(OpusEncodingConfig(legacyConfig.bitrate, legacyConfig.complexity, legacyConfig.useFec, legacyConfig.packetLossPercent, legacyConfig.useConstrainedVbr))
            assertEquals(legacy.prepare(), candidate.prepare())
            repeat(3) { frame ->
                val pcm = ByteBuffer.allocate(1920).order(ByteOrder.LITTLE_ENDIAN).apply { repeat(960) { putShort((sin((it + frame * 960) * Math.PI / 48) * 3000).toInt().toShort()) } }.array()
                assertArrayEquals(legacy.encodeFrame(pcm), candidate.encodeFrame(pcm))
            }
            assertNull(candidate.encodeFrame(ByteArray(1919))); assertNull(legacy.encodeFrame(ByteArray(1919)))
            legacy.release(); candidate.release(); assertNull(candidate.encodeFrame(ByteArray(1920))); assertNull(legacy.encodeFrame(ByteArray(1920)))
        }
    }
}
