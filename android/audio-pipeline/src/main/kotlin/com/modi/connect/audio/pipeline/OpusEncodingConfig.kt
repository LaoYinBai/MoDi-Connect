package com.modi.connect.audio.pipeline

/** Encoder-only profile. Defaults preserve the existing pipeline; no network address or transport choice. */
data class OpusEncodingConfig(val bitrate: Int = 128000, val complexity: Int = 10, val useFec: Boolean = true,
    val packetLossPercent: Int = 15, val useConstrainedVbr: Boolean = true)
