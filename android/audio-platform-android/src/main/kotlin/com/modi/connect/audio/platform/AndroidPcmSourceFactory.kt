package com.modi.connect.audio.platform

import android.content.Context
import com.modi.connect.core.plugins.BusinessInstanceRequest
import com.modi.connect.plugins.audio.CapturePcmSourceLease

/** Audio-specific platform composition, not a Runtime branch or a permission grant.
 * A scope-bound service resolver supplies one such usage per business generation.
 * The host retains projection/FGS ownership; this usage owns only its AudioRecord/mute leases.
 */
object AndroidPcmSourceFactory {
    fun microphone(gain: Float = 1f, bufferMultiplier: Int = 4,
        diagnostic: (String, String) -> Unit = { _, _ -> }): CapturePcmSourceLease =
        CapturePcmSourceLease(listOf(AndroidAudioCaptureInput.microphone(bufferMultiplier, diagnostic).apply { volume = gain }), diagnostic, configuredRoute = 2)

    fun system(owner: ProjectionOwner, request: BusinessInstanceRequest, context: Context, gain: Float = 1f, bufferMultiplier: Int = 32,
        diagnostic: (String, String) -> Unit = { _, _ -> }): CapturePcmSourceLease =
        CapturePcmSourceLease(listOf(AndroidAudioCaptureInput.system(owner.androidProjection(request), context.applicationContext, bufferMultiplier,
            ensureCurrent = { owner.ensureAudioBinding(request) }, diagnostic = diagnostic).apply { volume = gain }), diagnostic)

    fun mixed(owner: ProjectionOwner, request: BusinessInstanceRequest, context: Context, gain: Float = 1f, micBufferMultiplier: Int = 4, systemBufferMultiplier: Int = 32,
        diagnostic: (String, String) -> Unit = { _, _ -> }): CapturePcmSourceLease =
        CapturePcmSourceLease(listOf(
            AndroidAudioCaptureInput.microphone(micBufferMultiplier, diagnostic).apply { volume = gain },
            AndroidAudioCaptureInput.system(owner.androidProjection(request), context.applicationContext, systemBufferMultiplier,
                ensureCurrent = { owner.ensureAudioBinding(request) }, diagnostic = diagnostic).apply { volume = gain },
        ), diagnostic, configuredRoute = 3)
}
