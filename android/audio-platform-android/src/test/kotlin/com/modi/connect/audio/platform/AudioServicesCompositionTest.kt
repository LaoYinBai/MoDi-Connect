package com.modi.connect.audio.platform

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.plugins.audio.*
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

class AudioServicesCompositionTest {
    @Test fun `actual source and sending plugins encode controlled PCM through scoped SDK services`() = runBlocking { withTimeout(8000) {
        val channels = Channels(); val inputs = ConcurrentHashMap<BusinessInstanceId, Input>()
        val platform = AndroidAudioServicesPlugin { context ->
            CapturePcmSourceLease(listOf(Input().also { inputs[checkNotNull(context.business).id] = it }))
        }
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(Channels.declaration, { channels }),
            HostPluginDefinition(AndroidAudioServicesPlugin.declaration, { platform }), HostPluginDefinition(AudioPlugin.declaration, { AudioPlugin() })))
        host.initialize(); assertTrue(inputs.isEmpty())
        assertTrue(host.getPublishedCapabilities().any { it.capabilityId == AudioPlugin.sendCapability && it.contractVersion == "0.1.0" })
        val a = host.createBusiness(AudioPlugin.declaration.id, BusinessScope.forPeer(PeerId.parse("a")))
        val b = host.createBusiness(AudioPlugin.declaration.id, BusinessScope.forPeer(PeerId.parse("b")))
        try {
            a.start(); b.start(); inputs.getValue(a.snapshot.id).pcm.put(ByteArray(1920)); inputs.getValue(b.snapshot.id).pcm.put(ByteArray(1920))
            assertTrue(channels.lanes.getValue(a.snapshot.id).sent.receive().isNotEmpty()); channels.lanes.getValue(b.snapshot.id).sent.receive()
            a.stop(); assertEquals(1, inputs.getValue(a.snapshot.id).released.get()); assertEquals(0, inputs.getValue(b.snapshot.id).released.get())
            inputs.getValue(b.snapshot.id).pcm.put(ByteArray(1920)); assertTrue(channels.lanes.getValue(b.snapshot.id).sent.receive().isNotEmpty()); b.stop()
        } finally { host.shutdown() }
    } }
    // Controlled approved Channel substitute only; no physical transport or authentication is claimed.
    private class Channels : IPlugin, IServicePlugin {
        val lanes = ConcurrentHashMap<BusinessInstanceId, Lane>()
        companion object { val declaration = PluginManifest(PluginId.parse("test.approved-channel"), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService),
            providedServices = listOf(ProvidedService(AudioPlugin.channelFactory, "0.1.0"))) }
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(AudioPlugin.channelFactory, IChannelFactory::class.java) { context -> object : IChannelFactory {
                override suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease =
                    Lane(checkNotNull(context.business)).also { lanes[it.ownerId] = it }
                override suspend fun openMessages(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelMessageLease = error("Sending only")
            } }
        }
    }
    private class Lane(request: BusinessInstanceRequest) : IChannelLease {
        override val ownerId = request.id; override val generation = request.generation
        override val sessionId = SessionId.parse(request.id.value.toString()); override val channelId = ChannelId.parse("audio/primary")
        val sent = Channel<ByteArray>(8)
        override suspend fun send(payload: ByteArray) { sent.send(payload.copyOf()) }
        override suspend fun updateLocalProperties(properties: ChannelProperties) { }
        override fun watchPeerProperties(): Flow<ChannelProperties> = flowOf(ChannelProperties(listOf(ChannelProperty("audio.route-ack", "1"))))
        override fun receive(): Flow<ByteArray> = emptyFlow()
        override suspend fun release() { }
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
        override fun stop() { stopped = true; pcm.offer(ByteArray(0)) }
        override fun release() { released.incrementAndGet(); stop() }
    }
}
