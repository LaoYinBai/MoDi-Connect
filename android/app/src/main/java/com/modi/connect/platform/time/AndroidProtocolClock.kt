package com.modi.connect.platform.time

import android.os.SystemClock

internal object AndroidProtocolClock {
    fun nowUs(): Long = SystemClock.elapsedRealtimeNanos() / 1_000
}
