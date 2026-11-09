package com.modi.connect.plugins.audio

import com.modi.connect.audio.pipeline.*
import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.EOFException

/** Owns one encoder, one bounded queue, capture usage and one logical channel binding.
 * Raw Opus only: the granted Channel's approved adapter owns sequence and wire encoding.
 */
internal class AudioSendingInstance(
    private val context: IBusinessContext,
    config: OpusEncodingConfig,
    private val clock: () -> Long,
    private val stopped: (AudioSendingInstance) -> Unit,
) : IBusinessInstance {
    private val captured = java.util.concurrent.atomic.AtomicLong(); private val encoded = java.util.concurrent.atomic.AtomicLong(); private val sent = java.util.concurrent.atomic.AtomicLong()
    private val lastSent = java.util.concurrent.atomic.AtomicLong()
    val metrics get(): AudioSendMetrics {
        val timestamp = lastSent.get(); val count = sent.get(); val elapsed = clock() - timestamp
        return AudioSendMetrics(context.request, captured.get(), encoded.get(), count, count > 0 && elapsed in 0..3_000_000_000L)
    }
    private val lifecycle = Mutex()
    private val pipeline = AudioEncodingPipeline(config)
    private val queue = Channel<ByteArray>(64)
    private var source: IServiceLease<IAudioPcmSource>? = null
    private var factory: IServiceLease<IChannelFactory>? = null
    private var channel: IChannelLease? = null
    private var ownsChannel = false
    private val work = mutableListOf<IOwnedWork>()
    private var stopFailure: Throwable? = null
    @Volatile override var snapshot = context.request.let { BusinessInstanceSnapshot(it.id, it.scope, it.generation, BusinessInstanceState.Created) }
        private set

    override suspend fun start() = lifecycle.withLock {
        check(snapshot.state == BusinessInstanceState.Created) { "A fresh business generation is required" }
        snapshot = snapshot.copy(state = BusinessInstanceState.Starting)
        factory = context.services.acquire(AudioPlugin.channelFactory, IChannelFactory::class.java)
        val lane = factory!!.service.open(ChannelId.parse("audio/primary"), AudioPlugin.sendCapability, ChannelFlowDirection.SendOnly)
        channel = lane
        check(lane.ownerId == context.request.id && lane.generation == context.request.generation) { "Audio channel owner or generation mismatch" }
        ownsChannel = true
        source = context.services.acquire(AudioPlugin.pcmSource, IAudioPcmSource::class.java)
        val route = source!!.service.route
        require(route in 1..4) { "Unsupported audio route" }
        lane.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route", route.toString()))))
        val acknowledgement = lane.watchPeerProperties().first { properties -> properties.values.any { it.name == "audio.route-ack" || it.name == "audio.route-error" } }
        check(acknowledgement.values.singleOrNull { it.name == "audio.route-ack" }?.value == route.toString()) { "Peer audio output unavailable" }
        check(pipeline.prepare()) { "Audio encoder initialization failed" }
        work += context.resources.launch { for (payload in queue) { lane.send(payload); lastSent.set(clock()); sent.incrementAndGet() } }
        work += context.resources.launch {
            source!!.service.frames().collect { pcm ->
                captured.incrementAndGet()
                pipeline.feed(pcm) { opus ->
                    encoded.incrementAndGet()
                    // Preserve the existing live-audio queue capacity and oldest-frame drop rule.
                    if (!queue.trySend(opus).isSuccess) { queue.tryReceive(); queue.trySend(opus) }
                }
            }
            throw EOFException("Audio capture ended unexpectedly")
        }
        source!!.service.awaitReady()
        snapshot = snapshot.copy(state = BusinessInstanceState.Running)
    }

    override suspend fun stop() = lifecycle.withLock {
        stopFailure?.let { throw it }
        if (snapshot.state == BusinessInstanceState.Stopped) return@withLock
        snapshot = snapshot.copy(state = BusinessInstanceState.Stopping)
        withContext(NonCancellable) {
            val errors = mutableListOf<Throwable>()
            work.forEach { it.requestCancel() }
            queue.cancel()
            for (task in work) {
                try { task.awaitCompletion() }
                catch (_: CancellationException) { /* Only the owned work was requested to stop. */ }
                catch (error: Exception) {
                    // Await proved termination. The host observes work failure separately;
                    // it is not evidence that capture/channel cleanup failed.
                    snapshot = snapshot.copy(failure = PluginFailure(PluginFailureCode.InternalFailure, error.javaClass.simpleName))
                }
            }
            pipeline.release()
            source?.let { lease -> try { lease.release() } catch (error: Throwable) { errors.add(error) } }
            if (ownsChannel) channel?.let { lease -> try { lease.release() } catch (error: Throwable) { errors.add(error) } }
            factory?.let { lease -> try { lease.release() } catch (error: Throwable) { errors.add(error) } }
            if (errors.isNotEmpty()) {
                val failure = errors.first().apply { errors.drop(1).forEach(::addSuppressed) }
                stopFailure = failure
                snapshot = snapshot.copy(state = BusinessInstanceState.StopFailed,
                    failure = PluginFailure(PluginFailureCode.CleanupIncomplete, failure.javaClass.simpleName))
                throw failure
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            stopped(this@AudioSendingInstance)
        }
    }
}
