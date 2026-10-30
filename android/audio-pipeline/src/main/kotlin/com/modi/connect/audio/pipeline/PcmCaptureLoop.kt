package com.modi.connect.audio.pipeline

import java.util.concurrent.locks.ReentrantLock
import java.util.concurrent.CompletableFuture
import kotlin.concurrent.withLock

/** Instance-bound input. Stop must unblock read/warmup without closing another usage. */
interface IPcmCaptureSource {
    fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int
    fun warmup()
    fun restart(): Boolean
    fun reapplyGain()
    fun stop()
}
enum class PcmCaptureState { Idle, Running, Stopping, Stopped, Faulted, StopFailed }

/** Audio-owned worker; no Android, links, host registry or protocol dependency.
 * Stop requests only these inputs to stop, then joins the real worker before accepting Start.
 */
class PcmCaptureLoop(private val onPcmFrame: (ByteArray) -> Unit, private val diagnostic: (String, String) -> Unit = { _, _ -> }) {
    companion object {
        private const val WATCHDOG_NULL_THRESHOLD = 15
        private const val WATCHDOG_MAX_RESTARTS = 5
    }
    private val lifecycle = ReentrantLock()
    private val sourceCommands = Any()
    @Volatile var state = PcmCaptureState.Idle
        private set
    @Volatile var failure: Throwable? = null
        private set
    @Volatile private var runRequested = false
    @Volatile private var thread: Thread? = null
    private var inputs = emptyList<IPcmCaptureSource>()
    private var stopFailure: Throwable? = null
    private var inputsStopRequested = false
    private var inputStopErrors = emptyList<Throwable>()
    @Volatile private var workCompletion = CompletableFuture.completedFuture(Unit)
    /** Worker termination only; native cleanup still requires stop/release by its owner. */
    val completion: java.util.concurrent.CompletionStage<Unit> get() = workCompletion
    val streaming get() = state == PcmCaptureState.Running
    val canStart get() = state == PcmCaptureState.Idle || state == PcmCaptureState.Stopped

    fun startSingle(source: IPcmCaptureSource): Boolean = start(listOf(source))
    fun startMixed(microphone: IPcmCaptureSource, system: IPcmCaptureSource): Boolean = start(listOf(microphone, system))
    private fun start(sources: List<IPcmCaptureSource>): Boolean {
        if (!canStart) return false
        return lifecycle.withLock {
            if (!canStart || thread != null) return@withLock false
            inputs = sources.toList(); failure = null; inputsStopRequested = false; inputStopErrors = emptyList()
            runRequested = true; state = PcmCaptureState.Running
            val completed = CompletableFuture<Unit>(); workCompletion = completed
            val worker = Thread({
                try {
                    sources.forEach { it.warmup() }
                    if (sources.size == 1) singleLoop(sources[0]) else mixLoop(sources[0], sources[1])
                } catch (error: Exception) {
                    failure = error; runRequested = false
                    if (state == PcmCaptureState.Running) state = PcmCaptureState.Faulted
                    try { diagnostic("error", "AUDIO_CAPTURE_WORK_FAILED: ${error.javaClass.simpleName}") }
                    catch (logError: Exception) { error.addSuppressed(logError) }
                } finally {
                    val error = failure
                    if (error == null) completed.complete(Unit) else completed.completeExceptionally(error)
                }
            }, if (sources.size == 1) "audio-capture" else "audio-mix")
            thread = worker
            try { worker.start() }
            catch (error: Exception) { thread = null; runRequested = false; state = PcmCaptureState.Faulted; failure = error; completed.completeExceptionally(error); throw error }
            true
        }
    }
    fun stop() {
        check(Thread.currentThread() !== thread) { "Capture worker cannot join itself" }
        lifecycle.withLock {
            stopFailure?.let { throw it }
            val worker = thread ?: run { state = PcmCaptureState.Stopped; return }
            state = PcmCaptureState.Stopping; runRequested = false
            if (!inputsStopRequested) {
                val errors = mutableListOf<Throwable>()
                inputsStopRequested = true
                synchronized(sourceCommands) {
                    inputs.forEach { source -> try { source.stop() } catch (error: Exception) { errors.add(error) } }
                }
                inputStopErrors = errors.toList()
            }
            // No timeout-based fake stop. Interruption preserves refs/Stopping for a later join.
            worker.join()
            thread = null; inputs = emptyList()
            if (inputStopErrors.isNotEmpty()) {
                val error = inputStopErrors.first().apply { inputStopErrors.drop(1).forEach(::addSuppressed) }
                stopFailure = error; state = PcmCaptureState.StopFailed; throw error
            }
            state = PcmCaptureState.Stopped
        }
    }
    private fun read(source: IPcmCaptureSource, buffer: ByteArray): Int = source.readFrame(buffer, 0, buffer.size).also {
        require(it in 0..buffer.size && it % 2 == 0) { "Capture source returned invalid PCM16LE length" }
    }
    private fun singleLoop(capturer: IPcmCaptureSource) {
        var failCount = 0
        var watchdogCount = 0
        var restartAttempts = 0
        val buf = ByteArray(AudioEncoder.FRAME_BYTES)

        while (runRequested) {
            val n = read(capturer, buf)
            if (n > 0) {
                failCount = 0
                watchdogCount = 0
                restartAttempts = 0
                val pcm = if (n == AudioEncoder.FRAME_BYTES) buf else buf.copyOf(n)
                onPcmFrame(pcm)
            } else {
                failCount++
                watchdogCount++
                if (failCount > 10) { Thread.sleep(2); failCount = 0 }
                if (watchdogCount >= WATCHDOG_NULL_THRESHOLD && restartAttempts < WATCHDOG_MAX_RESTARTS) {
                    restartAttempts++
                    diagnostic("warning", "Watchdog: restarting capturer (attempt $restartAttempts)")
                    synchronized(sourceCommands) {
                        if (runRequested) {
                            if (capturer.restart()) { capturer.reapplyGain(); watchdogCount = 0 }
                            else Thread.sleep(50)
                        }
                    }
                }
            }
        }
        diagnostic("info", "singleLoop exited")
    }

    // ── 混音采集循环（MODE_MIX） ──

    private fun mixLoop(mic: IPcmCaptureSource, sys: IPcmCaptureSource) {
        var failCount = 0
        var watchdogCount = 0
        var restartAttempts = 0
        val bufA = ByteArray(AudioEncoder.FRAME_BYTES)
        val bufB = ByteArray(AudioEncoder.FRAME_BYTES)

        while (runRequested) {
            val nA = read(mic, bufA)
            val nB = read(sys, bufB)
            val pcmPart = when {
                nA > 0 && nB > 0 -> AudioMixer.mix(
                    if (nA == AudioEncoder.FRAME_BYTES) bufA else bufA.copyOf(nA),
                    if (nB == AudioEncoder.FRAME_BYTES) bufB else bufB.copyOf(nB)
                )
                nA > 0 -> if (nA == AudioEncoder.FRAME_BYTES) bufA else bufA.copyOf(nA)
                nB > 0 -> if (nB == AudioEncoder.FRAME_BYTES) bufB else bufB.copyOf(nB)
                else -> {
                    failCount++
                    watchdogCount++
                    if (failCount > 10) { Thread.sleep(2); failCount = 0 }
                    if (watchdogCount >= WATCHDOG_NULL_THRESHOLD && restartAttempts < WATCHDOG_MAX_RESTARTS) {
                        restartAttempts++
                        diagnostic("warning", "Mix watchdog: restarting capturers (attempt $restartAttempts)")
                        synchronized(sourceCommands) {
                            if (runRequested) {
                                if (mic.restart()) mic.reapplyGain()
                                if (sys.restart()) sys.reapplyGain()
                            }
                        }
                        watchdogCount = 0
                    }
                    continue
                }
            }
            failCount = 0
            watchdogCount = 0
            restartAttempts = 0
            onPcmFrame(pcmPart)
        }
        diagnostic("info", "mixLoop exited")
    }

}
