/*
 * MoDi Connect - Cross-device interconnection protocol
 * Copyright (C) 2026 Silvite
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
package com.modi.connect.audio

import com.modi.connect.audio.pipeline.AudioEncoder as PipelineEncoder
import com.modi.connect.audio.pipeline.OpusEncodingConfig
import com.modi.connect.core.infrastructure.Log

/** Temporary consumer migration seam. Only maps existing settings/logging into the isolated audio module. */
class AudioEncoder(config: AudioConfig = AudioConfig.DEFAULT) {
    companion object {
        private const val TAG = "AudioEncoder"
        const val SAMPLE_RATE = PipelineEncoder.SAMPLE_RATE
        const val FRAME_MS = PipelineEncoder.FRAME_MS
        val FRAME_SIZE = PipelineEncoder.FRAME_SIZE
        val FRAME_BYTES = PipelineEncoder.FRAME_BYTES
        const val BITRATE = PipelineEncoder.BITRATE
    }
    private val pipeline = PipelineEncoder(OpusEncodingConfig(config.bitrate, config.complexity, config.useFec, config.packetLossPercent, config.useConstrainedVbr)) { message ->
        if (message.startsWith("AUDIO_ENCODER_START_FAILED")) Log.e(TAG, message) else Log.w(TAG, message)
    }
    fun prepare(): Boolean = pipeline.prepare()
    fun encodeFrame(pcm: ByteArray): ByteArray? = pipeline.encodeFrame(pcm)
    fun release() = pipeline.release()
}