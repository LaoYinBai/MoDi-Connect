package com.modi.connect.audio.platform

import android.content.Context
import android.media.projection.MediaProjection
import com.modi.connect.core.plugins.IServiceLease
import com.modi.connect.plugins.audio.CapturePcmSourceLease
import com.modi.connect.plugins.audio.IAudioPcmSource

/** Audio-specific platform composition, not a Runtime branch or a permission grant.
 * A scope-bound service resolver supplies one such usage per business generation.
 * The host retains projection/FGS ownership; this usage owns only its AudioRecord/mute leases.
 */
object AndroidPcmSourceFactory {
    fun microphone(gain: Float = 1f, bufferMultiplier: Int = 4,
        diagnostic: (String, String) -> Unit = { _, _ -> }): IServiceLease<IAudioPcmSource> =
        CapturePcmSourceLease(listOf(AndroidAudioCaptureInput.microphone(bufferMultiplier, diagnostic).apply { volume = gain }), diagnostic)

    fun system(projection: MediaProjection, context: Context, gain: Float = 1f, bufferMultiplier: Int = 32,
        diagnostic: (String, String) -> Unit = { _, _ -> }): IServiceLease<IAudioPcmSource> =
        CapturePcmSourceLease(listOf(AndroidAudioCaptureInput.system(projection, context.applicationContext, bufferMultiplier, diagnostic).apply { volume = gain }), diagnostic)

    fun mixed(projection: MediaProjection, context: Context, gain: Float = 1f, micBufferMultiplier: Int = 4, systemBufferMultiplier: Int = 32,
        diagnostic: (String, String) -> Unit = { _, _ -> }): IServiceLease<IAudioPcmSource> =
        CapturePcmSourceLease(listOf(
            AndroidAudioCaptureInput.microphone(micBufferMultiplier, diagnostic).apply { volume = gain },
            AndroidAudioCaptureInput.system(projection, context.applicationContext, systemBufferMultiplier, diagnostic).apply { volume = gain },
        ), diagnostic)
}
