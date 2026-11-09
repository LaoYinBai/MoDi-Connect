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

import com.modi.connect.audio.platform.AndroidMicrophoneCapturer
import com.modi.connect.core.infrastructure.Log

/** Temporary migration seam; platform resources and signal processing live in the audio plugin's platform module. */
class MicrophoneCapturer(config: AudioConfig = AudioConfig.DEFAULT) {
    companion object {
        const val SAMPLE_RATE = AndroidMicrophoneCapturer.SAMPLE_RATE
        const val FRAME_MS = AndroidMicrophoneCapturer.FRAME_MS
        val FRAME_SIZE = AndroidMicrophoneCapturer.FRAME_SIZE
        val FRAME_BYTES = AndroidMicrophoneCapturer.FRAME_BYTES
    }
    private val capture = AndroidMicrophoneCapturer(config.micBufferMultiplier) { level, message ->
        if (level == "error") Log.e("MicrophoneCapturer", message) else Log.w("MicrophoneCapturer", message)
    }
    var volume: Float
        get() = capture.volume
        set(value) { capture.volume = value }
    fun prepare(): Boolean = capture.prepare()
    fun start() = capture.start()
    fun warmup() = capture.warmup()
    fun readFrame(): ByteArray? = capture.readFrame()
    fun restart(): Boolean = capture.restart()
    fun stop() = capture.stop()
    fun release() = capture.release()
}
