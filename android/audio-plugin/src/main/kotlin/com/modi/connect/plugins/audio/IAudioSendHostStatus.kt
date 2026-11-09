package com.modi.connect.plugins.audio

import com.modi.connect.core.plugins.*

data class AudioSendMetrics(val request: BusinessInstanceRequest, val capturedFrames: Long, val encodedPackets: Long, val sentPackets: Long, val isSending: Boolean)
/** Native product profile only. Frontends receive the borrowed client backend's projection, not arbitrary-instance access. */
interface IAudioSendHostStatus : IHostControl { fun getMetrics(request: BusinessInstanceRequest): AudioSendMetrics? }
