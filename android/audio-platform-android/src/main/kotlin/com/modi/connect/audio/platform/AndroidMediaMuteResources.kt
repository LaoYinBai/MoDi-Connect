package com.modi.connect.audio.platform

import android.content.Context
import android.media.AudioManager

/** Platform composition for one actual system resource. No Runtime/global registry mutation. */
internal object AndroidMediaMuteResources {
    private val gate = Any()
    private var owned: MediaMuteLeasePool? = null
    private fun pool(context: Context): MediaMuteLeasePool = synchronized(gate) {
        owned ?: MediaMuteLeasePool(SharedPreferencesMuteRecoveryStore(context),
            AudioManagerVolumeController(context.getSystemService(Context.AUDIO_SERVICE) as AudioManager)).also { owned = it }
    }
    fun acquire(context: Context, nowEpochMillis: Long): IMediaMuteLease = pool(context).acquire(nowEpochMillis)
    fun restoreIfIdle(context: Context): Boolean = pool(context).restoreIfIdle()
    fun reconcileOnColdStart(context: Context, nowEpochMillis: Long): MuteReconcileResult = pool(context).reconcileOnColdStart(nowEpochMillis)
}
