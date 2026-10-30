package com.modi.connect.pluginhosting

import com.modi.connect.audio.pipeline.AudioEncoder
import com.modi.connect.audio.pipeline.OpusEncodingConfig
import org.junit.Assert.*
import org.junit.Test

/** Synthetic PCM computation only. Does not record a microphone, play audio, connect or request projection. */
class AudioEncoderRuntimeTest {
    @Test fun encoder_instances_are_independent_and_release_is_local() {
        val a = AudioEncoder(OpusEncodingConfig()); val b = AudioEncoder(OpusEncodingConfig())
        try {
            assertTrue(a.prepare()); assertTrue(b.prepare()); val pcm = ByteArray(1920) { (it % 71).toByte() }
            val first = a.encodeFrame(pcm); val second = b.encodeFrame(pcm)
            assertNotNull(first); assertArrayEquals(first, second)
            a.release(); assertNull(a.encodeFrame(pcm)); assertNotNull(b.encodeFrame(pcm))
            assertNull(b.encodeFrame(ByteArray(1919)))
        } finally { a.release(); b.release() }
    }
}
