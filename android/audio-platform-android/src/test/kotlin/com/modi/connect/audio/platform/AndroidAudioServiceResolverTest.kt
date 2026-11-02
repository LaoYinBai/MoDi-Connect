package com.modi.connect.audio.platform

import com.modi.connect.plugins.audio.*
import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class AndroidAudioServiceResolverTest {
    @Test fun `type mismatch and stopped scope refuse capture factory`() = runBlocking {
        val scope = OwnedResourceScope(); var created = 0
        val resolver = AndroidAudioServiceResolver(Missing(), scope) { created++; CapturePcmSourceLease(listOf(Input())) }
        assertNotNull(runCatching { resolver.acquire(AudioPlugin.pcmSource, Any::class.java) }.exceptionOrNull()); assertEquals(0, created)
        scope.stop(); assertNotNull(runCatching { resolver.acquire(AudioPlugin.pcmSource, IAudioPcmSource::class.java) }.exceptionOrNull()); assertEquals(0, created)
    }
    @Test fun `real sending plugin uses owned capture service and other peer keeps encoding after stop`() = runBlocking {
        val plugin = AudioPlugin(); val root = OwnedResourceScope()
        plugin.initialize(object : IPluginContext {
            override val pluginId = AudioPlugin.declaration.id; override val instanceId = PluginInstanceId.new()
            override val services = Missing(); override val resources = root
        })
        val inputs = ConcurrentHashMap<BusinessInstanceId, Input>(); val lanes = ConcurrentHashMap<BusinessInstanceId, Lane>()
        fun owner() = BusinessInstanceController(plugin, BusinessInstanceId.new(), BusinessScope.forPeer(PeerId.parse("approved-test-peer"))) { request, scope ->
            AndroidAudioServiceResolver(object : IServiceResolver {
                override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> {
                    check(capability == AudioPlugin.channelFactory)
                    val lane = Lane(request).also { lanes[request.id] = it }
                    val factory = object : IChannelFactory {
                        override suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease = lane
                        override suspend fun openMessages(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelMessageLease = error("Not a receiver")
                    }
                    return object : IServiceLease<T> { override val service = contract.cast(factory); override suspend fun release() { } }
                }
            }, scope) { CapturePcmSourceLease(listOf(Input().also { inputs[request.id] = it })) }
        }
        val a = owner(); val b = owner()
        try {
            a.start(); b.start(); inputs.getValue(a.snapshot.id).pcm.put(ByteArray(1920)); inputs.getValue(b.snapshot.id).pcm.put(ByteArray(1920))
            assertTrue(withTimeout(3000) { lanes.getValue(a.snapshot.id).sent.receive() }.isNotEmpty())
            withTimeout(3000) { lanes.getValue(b.snapshot.id).sent.receive() }
            a.stop(); assertEquals(1, inputs.getValue(a.snapshot.id).released.get()); assertEquals(0, inputs.getValue(b.snapshot.id).released.get())
            inputs.getValue(b.snapshot.id).pcm.put(ByteArray(1920)); withTimeout(3000) { lanes.getValue(b.snapshot.id).sent.receive() }
            b.stop(); assertEquals(1, inputs.getValue(b.snapshot.id).released.get())
        } finally { a.stop(); b.stop(); plugin.release(); root.stop() }
    }
    private class Missing : IServiceResolver {
        override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> = error("No approved channel")
    }
    private class Input : IAudioCaptureInput {
        val pcm = LinkedBlockingQueue<ByteArray>(); val released = AtomicInteger(); @Volatile private var stopped = false
        override fun prepare() = true; override fun start() = true
        override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
            val frame = pcm.poll(30, TimeUnit.MILLISECONDS) ?: return 0
            if (stopped) return 0
            frame.copyInto(buffer, offset); return frame.size
        }
        override fun warmup() { }; override fun restart() = false; override fun reapplyGain() { }
        override fun stop() { stopped = true; pcm.offer(ByteArray(0)) }; override fun release() { released.incrementAndGet(); stop() }
    }
    private class Lane(request: BusinessInstanceRequest) : IChannelLease {
        override val ownerId = request.id; override val generation = request.generation
        override val sessionId = SessionId.parse(request.id.value.toString()); override val channelId = ChannelId.parse("audio/primary")
        val sent = Channel<ByteArray>(8)
        override suspend fun send(payload: ByteArray) { sent.send(payload.copyOf()) }
        override suspend fun updateLocalProperties(properties: ChannelProperties) { }
        override fun watchPeerProperties(): Flow<ChannelProperties> = flowOf(ChannelProperties(listOf(ChannelProperty("audio.route-ack", "1"))))
        override fun receive(): Flow<ByteArray> = emptyFlow(); override suspend fun release() { }
    }
}
