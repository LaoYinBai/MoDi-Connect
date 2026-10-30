package com.modi.connect.audio.pipeline

/** PCM framing and codec state belong to one audio business instance, never to a link.
 * The caller serializes feed/reset/release, as in the existing capture loop.
 * This module emits raw Opus only; sequence allocation and wire encoding are not audio algorithms.
 */
class AudioEncodingPipeline(
    config: OpusEncodingConfig = OpusEncodingConfig(),
    diagnostic: (String) -> Unit = {},
) {
    private val encoder = AudioEncoder(config, diagnostic)
    private val frames = PcmFrameAssembler(AudioEncoder.FRAME_BYTES)
    fun prepare(): Boolean = encoder.prepare()
    fun feed(pcm: ByteArray, onOpus: (ByteArray) -> Unit) {
        frames.push(pcm) { frame -> encoder.encodeFrame(frame)?.let(onOpus) }
    }
    // Do not reset the Opus predictor: the previous product reset only partial PCM.
    fun reset() = frames.reset()
    fun release() = encoder.release()
}
