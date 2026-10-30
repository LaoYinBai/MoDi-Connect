package com.modi.connect.audio

import android.content.Context
import com.modi.connect.core.infrastructure.Log

typealias SharedPreferencesMuteRecoveryStore = com.modi.connect.audio.platform.SharedPreferencesMuteRecoveryStore

/** Application entry maps diagnostics only; it cannot own the native recovery algorithm. */
object AndroidMuteRecovery {
    fun reconcileOnColdStart(context: Context): MuteReconcileResult =
        com.modi.connect.audio.platform.AndroidMuteRecovery.reconcileOnColdStart(context) { Log.i("MuteRecovery", it) }
    fun restoreAndClear(context: Context): Boolean =
        com.modi.connect.audio.platform.AndroidMuteRecovery.restoreAndClear(context)
}
