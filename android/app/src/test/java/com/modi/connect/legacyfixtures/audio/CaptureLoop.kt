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

import android.content.Context
import android.media.projection.MediaProjection
import com.modi.connect.audio.pipeline.IPcmCaptureSource
import com.modi.connect.audio.pipeline.PcmCaptureLoop
import com.modi.connect.core.adapters.MicCapturerAdapter
import com.modi.connect.core.adapters.SystemAudioCapturerAdapter
import com.modi.connect.core.infrastructure.Log
import com.modi.connect.core.interfaces.IAudioCapturer

/** Existing platform wiring only; worker, PCM mixing and watchdog belong to the audio pipeline. */
class CaptureLoop(private val config: AudioConfig, private val streamGain: StreamGain, onPcmFrame: (ByteArray) -> Unit) {
    private var micCapturer: IAudioCapturer? = null
    private var sysCapturer: IAudioCapturer? = null
    private var releaseFailure: Exception? = null
    private val worker = PcmCaptureLoop(onPcmFrame) { level, message ->
        when (level) {
            "error" -> Log.e("CaptureLoop", message)
            "warning" -> Log.w("CaptureLoop", message)
            else -> Log.i("CaptureLoop", message)
        }
    }
    val streaming get() = worker.streaming
    val mic get() = micCapturer
    val sys get() = sysCapturer

    @Synchronized fun start(mode: Int, proj: MediaProjection?, ctx: Context?): Boolean {
        if (!worker.canStart || releaseFailure != null) return false
        releasePrepared()
        try {
            when (mode) {
                AudioPipeline.MODE_MIC -> {
                    val mic = MicCapturerAdapter(); micCapturer = mic
                    mic.volume = streamGain.value
                    if (!mic.prepare(config) || !mic.start()) { releasePrepared(); return false }
                }
                AudioPipeline.MODE_SYSTEM -> {
                    if (proj == null) return false
                    val sys = SystemAudioCapturerAdapter(proj, ctx); sysCapturer = sys
                    sys.volume = streamGain.value
                    if (!sys.prepare(config) || !sys.start()) { releasePrepared(); return false }
                }
                AudioPipeline.MODE_MIX -> {
                    if (proj == null) return false
                    val sys = SystemAudioCapturerAdapter(proj, ctx); sysCapturer = sys
                    val mic = MicCapturerAdapter(); micCapturer = mic
                    sys.volume = streamGain.value; mic.volume = streamGain.value
                    if (!sys.prepare(config) || !mic.prepare(config)) { releasePrepared(); return false }
                    if (!mic.start() || !sys.start()) { releasePrepared(); return false }
                }
                else -> return false
            }
            val started = if (mode == AudioPipeline.MODE_MIX) worker.startMixed(Input(micCapturer!!), Input(sysCapturer!!))
                else worker.startSingle(Input(micCapturer ?: sysCapturer!!))
            if (!started) releasePrepared()
            return started
        } catch (error: Exception) {
            try { releasePrepared() } catch (cleanup: Exception) { if (cleanup !== error) error.addSuppressed(cleanup) }
            throw error
        }
    }
    @Synchronized fun stop(releaseSystemAudio: Boolean = false) {
        worker.stop()
        if (releaseSystemAudio) {
            try { sysCapturer?.release(); sysCapturer = null }
            catch (error: Exception) { releaseFailure = error; throw error }
        }
    }
    @Synchronized fun release() {
        worker.stop()
        releasePrepared()
    }
    private fun releasePrepared() {
        releaseFailure?.let { throw it }
        val failures = mutableListOf<Exception>()
        try { micCapturer?.release(); micCapturer = null } catch (error: Exception) { failures.add(error) }
        try { sysCapturer?.release(); sysCapturer = null } catch (error: Exception) { failures.add(error) }
        if (failures.isNotEmpty()) {
            val error = failures.first().apply { failures.drop(1).forEach(::addSuppressed) }
            releaseFailure = error; throw error
        }
    }
    private inner class Input(private val capture: IAudioCapturer) : IPcmCaptureSource {
        override fun readFrame(buffer: ByteArray, offset: Int, count: Int) = capture.readFrame(buffer, offset, count)
        override fun warmup() = capture.warmup()
        override fun restart() = capture.restart()
        override fun stop() = capture.stop()
        override fun reapplyGain() {
            when (capture) {
                is MicCapturerAdapter -> capture.volume = streamGain.value
                is SystemAudioCapturerAdapter -> capture.volume = streamGain.value
            }
        }
    }
}
