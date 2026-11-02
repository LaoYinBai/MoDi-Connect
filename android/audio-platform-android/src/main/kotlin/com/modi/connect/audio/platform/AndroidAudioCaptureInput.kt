package com.modi.connect.audio.platform

import android.content.Context
import android.media.projection.MediaProjection
import com.modi.connect.plugins.audio.IAudioCaptureInput

/** Native audio usage only. Construction does not open AudioRecord or acquire permissions.
 * System capture requires the host's current, already approved projection and foreground service.
 * Releasing this input never stops the host's projection or another capture usage.
 */
class AndroidAudioCaptureInput private constructor(
    private val prepareNative: () -> Boolean,
    private val startNative: () -> Unit,
    private val readNative: () -> ByteArray?,
    private val warmupNative: () -> Unit,
    private val restartNative: () -> Boolean,
    private val stopNative: () -> Unit,
    private val releaseNative: () -> Unit,
    private val getVolume: () -> Float,
    private val setVolume: (Float) -> Unit,
) : IAudioCaptureInput {
    var volume: Float
        get() = getVolume()
        set(value) = setVolume(value)
    override fun prepare() = prepareNative()
    override fun start(): Boolean { startNative(); return true }
    override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
        require(offset >= 0 && count >= 0 && offset <= buffer.size - count)
        val pcm = readNative() ?: return 0
        val length = minOf(pcm.size, count); pcm.copyInto(buffer, offset, 0, length); return length
    }
    override fun warmup() = warmupNative()
    override fun restart() = restartNative()
    override fun reapplyGain() { volume = volume }
    override fun stop() = stopNative()
    override fun release() = releaseNative()

    companion object {
        fun system(owner: ProjectionOwner, request: com.modi.connect.core.plugins.BusinessInstanceRequest, context: Context?,
            bufferMultiplier: Int = 32, diagnostic: (String, String) -> Unit = { _, _ -> }): AndroidAudioCaptureInput =
            system(owner.androidProjection(request), context, bufferMultiplier, { owner.ensureAudioBinding(request) }, diagnostic)
        fun microphone(bufferMultiplier: Int = 4, diagnostic: (String, String) -> Unit = { _, _ -> }): AndroidAudioCaptureInput {
            val native = AndroidMicrophoneCapturer(bufferMultiplier, diagnostic)
            return AndroidAudioCaptureInput(native::prepare, native::start, native::readFrame, native::warmup,
                native::restart, native::stop, native::release, { native.volume }, { native.volume = it })
        }
        fun system(projection: MediaProjection, context: Context?, bufferMultiplier: Int = 32,
            ensureCurrent: () -> Unit = {},
            diagnostic: (String, String) -> Unit = { _, _ -> }): AndroidAudioCaptureInput {
            val native = AndroidSystemAudioCapturer(bufferMultiplier, diagnostic)
            return AndroidAudioCaptureInput(
                { ensureCurrent(); native.prepare(projection, context) },
                { ensureCurrent(); native.start() },
                { ensureCurrent(); native.readFrame().also { ensureCurrent() } },
                { ensureCurrent(); native.warmup() },
                { ensureCurrent(); native.restart() }, native::stop, native::release, { native.volume }, { native.volume = it })
        }
    }
}
