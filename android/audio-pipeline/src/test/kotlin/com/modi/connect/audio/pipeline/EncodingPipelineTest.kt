package com.modi.connect.audio.pipeline

import com.modi.connect.audio.AudioConfig
import org.junit.Assert.*
import org.junit.Test

class EncodingPipelineTest {
    @Test fun `fragmented PCM and reset match the frozen 1_0_8 pipeline byte for byte`() {
        for (config in listOf(AudioConfig.DEFAULT, AudioConfig(bitrate = 64000, complexity = 5, useFec = false, packetLossPercent = 0))) {
            val oldEncoder = com.modi.connect.audio.AudioEncoder(config)
            val oldFrames = com.modi.connect.audio.PcmFrameAssembler(1920)
            val expected = mutableListOf<ByteArray>()
            val actual = mutableListOf<ByteArray>()
            val next = AudioEncodingPipeline(OpusEncodingConfig(config.bitrate, config.complexity, config.useFec, config.packetLossPercent, config.useConstrainedVbr))
            assertTrue(oldEncoder.prepare()); assertTrue(next.prepare())
            fun feed(bytes: ByteArray) {
                oldFrames.push(bytes) { oldEncoder.encodeFrame(it)?.let(expected::add) }
                next.feed(bytes, actual::add)
            }
            feed(ByteArray(13) { it.toByte() }); feed(ByteArray(6800) { (it * 19).toByte() })
            oldFrames.reset(); next.reset()
            feed(ByteArray(3840) { (it * 7).toByte() })
            assertEquals(5, expected.size); assertEquals(expected.size, actual.size)
            expected.zip(actual).forEach { (a, b) -> assertArrayEquals(a, b) }
            oldEncoder.release(); next.release()
        }
    }

    @Test fun `stopping one encoder leaves another instance and its pending PCM intact`() {
        val first = AudioEncodingPipeline(); val second = AudioEncodingPipeline()
        assertTrue(first.prepare()); assertTrue(second.prepare())
        var firstCount = 0; var secondCount = 0
        first.feed(ByteArray(960)) { firstCount++ }; second.feed(ByteArray(960)) { secondCount++ }
        first.release()
        first.feed(ByteArray(1920)) { firstCount++ }; second.feed(ByteArray(960)) { secondCount++ }
        assertEquals(0, firstCount); assertEquals(1, secondCount)
        second.release()
    }
}
