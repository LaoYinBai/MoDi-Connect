package com.modi.connect.plugins.audio

import com.modi.connect.core.plugins.*
import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test

class AudioPluginTest {
    @Test fun `host metrics count real capture encode and send per generation without claiming activity early`() = runBlocking { withTimeout(5000) {
        val fixture = Fixture(); fixture.load(); val owner = fixture.owner()
        owner.start(); val request = owner.snapshot.let { BusinessInstanceRequest(it.id, it.scope, it.generation) }
        assertEquals(0, fixture.plugin.getMetrics(request)!!.sentPackets)
        fixture.sources.getValue(owner.snapshot.id).pcm.send(ByteArray(1920))
        fixture.channels.getValue(owner.snapshot.id).sent.receive()
        val metrics = fixture.plugin.getMetrics(request)!!
        assertTrue(metrics.capturedFrames > 0); assertTrue(metrics.encodedPackets > 0)
        while (fixture.plugin.getMetrics(request)!!.sentPackets == 0L) yield()
        owner.stop(); assertNull(fixture.plugin.getMetrics(request)); owner.start()
        assertNull(fixture.plugin.getMetrics(request)); owner.stop(); fixture.unload()
    } }
    @Test fun `lifetime send count does not imply current streaming after the activity deadline`() = runBlocking { withTimeout(5000) {
        var now = 0L; val fixture = Fixture(clock = { now }); fixture.load(); val owner = fixture.owner()
        owner.start(); val request = owner.snapshot.let { BusinessInstanceRequest(it.id, it.scope, it.generation) }
        assertFalse(fixture.plugin.getMetrics(request)!!.isSending)
        fixture.sources.getValue(owner.snapshot.id).pcm.send(ByteArray(1920)); fixture.channels.getValue(owner.snapshot.id).sent.receive()
        while (fixture.plugin.getMetrics(request)!!.sentPackets == 0L) yield()
        assertTrue(fixture.plugin.getMetrics(request)!!.isSending)
        now = 4_000_000_000L
        assertTrue(fixture.plugin.getMetrics(request)!!.sentPackets > 0); assertFalse(fixture.plugin.getMetrics(request)!!.isSending)
        owner.stop(); fixture.unload()
    } }
    @Test fun `declaration describes only the implemented sending direction`() {
        val declaration = AudioPlugin.declaration
        assertEquals(listOf(CapabilityId.parse("business.audio.send")), declaration.providedCapabilities)
        assertEquals(CapabilityId.parse("business.audio.receive"), declaration.remoteRequirements.single()!!.capabilityId)
        assertEquals(PluginDeployment.Coordinated, declaration.deployment)
    }
    @Test fun `plugin encodes actual PCM and releases only the stopped business leases`() = runBlocking {
        val fixture = Fixture(); fixture.load()
        val a = fixture.owner(); val b = fixture.owner()
        a.start(); b.start()
        fixture.sources.getValue(a.snapshot.id).pcm.send(ByteArray(1920))
        fixture.sources.getValue(b.snapshot.id).pcm.send(ByteArray(1920))
        assertTrue(withTimeout(3000) { fixture.channels.getValue(a.snapshot.id).sent.receive() }.isNotEmpty())
        assertTrue(withTimeout(3000) { fixture.channels.getValue(b.snapshot.id).sent.receive() }.isNotEmpty())
        a.stop(); a.stop()
        assertEquals(1, fixture.channels.getValue(a.snapshot.id).releases)
        assertEquals(0, fixture.channels.getValue(b.snapshot.id).releases)
        assertEquals(1, fixture.sources.getValue(a.snapshot.id).releases)
        assertEquals(0, fixture.sources.getValue(b.snapshot.id).releases)
        fixture.sources.getValue(b.snapshot.id).pcm.send(ByteArray(1920))
        withTimeout(3000) { fixture.channels.getValue(b.snapshot.id).sent.receive() }
        b.stop(); fixture.unload()
    }

    @Test fun `foreign channel owner is refused before reading PCM`() = runBlocking {
        val fixture = Fixture(foreignChannel = true); fixture.load()
        val a = fixture.owner()
        assertNotNull(runCatching { a.start() }.exceptionOrNull())
        assertEquals(0, fixture.sources.size)
        assertEquals(1, fixture.serviceReleases)
        assertEquals(0, fixture.channels.values.single().releases)
        a.stop(); fixture.unload()
    }

    @Test fun `cleanup failure forbids restart rather than claiming stopped`() = runBlocking {
        val fixture = Fixture(failRelease = true); fixture.load()
        val a = fixture.owner(); a.start()
        assertNotNull(runCatching { a.stop() }.exceptionOrNull())
        assertEquals(BusinessInstanceState.StopFailed, a.snapshot.state)
        assertNotNull(runCatching { a.start() }.exceptionOrNull())
        assertNotNull(runCatching { fixture.unload() }.exceptionOrNull())
    }

    @Test fun `explicit restart gets a new generation with no stale PCM`() = runBlocking {
        val fixture = Fixture(); fixture.load()
        val a = fixture.owner(); a.start()
        val oldLane = fixture.channels.getValue(a.snapshot.id)
        val oldSource = fixture.sources.getValue(a.snapshot.id)
        oldSource.pcm.send(ByteArray(960))
        a.stop(); a.start()
        val nextLane = fixture.channels.getValue(a.snapshot.id)
        assertEquals(oldLane.generation.next(), nextLane.generation)
        assertEquals(1, oldLane.releases)
        assertEquals(1, oldSource.releases)
        fixture.sources.getValue(a.snapshot.id).pcm.send(ByteArray(1920))
        withTimeout(3000) { nextLane.sent.receive() }
        assertTrue(oldLane.sent.tryReceive().isFailure)
        a.stop(); fixture.unload()
    }

    @Test fun `loading starts no capture and a missing channel never falls back to a transport`() = runBlocking {
        val fixture = Fixture(missingChannel = true); fixture.load()
        assertTrue(fixture.channels.isEmpty()); assertTrue(fixture.sources.isEmpty())
        val a = fixture.owner()
        assertNotNull(runCatching { a.start() }.exceptionOrNull())
        assertTrue(fixture.sources.isEmpty()); assertTrue(fixture.channels.isEmpty())
        a.stop(); fixture.unload()
    }

    @Test fun `an unexpected capture end is reported to the business owner`() = runBlocking<Unit> {
        val fixture = Fixture(); fixture.load()
        val a = fixture.owner(); a.start()
        fixture.sources.getValue(a.snapshot.id).pcm.close()
        withTimeout(3000) { while (a.snapshot.state == BusinessInstanceState.Running) delay(1) }
        a.stop()
        assertNotNull(a.snapshot.failure)
        assertEquals(BusinessInstanceState.Stopped, a.snapshot.state)
        assertEquals(1, fixture.channels.getValue(a.snapshot.id).releases)
        a.start(); a.stop(); fixture.unload()
    }

    @Test fun `stop joins its in flight send while another business keeps transmitting`() = runBlocking<Unit> {
        val fixture = Fixture(); fixture.load()
        val a = fixture.owner(); val b = fixture.owner(); a.start(); b.start()
        val blocked = fixture.channels.getValue(a.snapshot.id)
        blocked.holdWrite = true
        fixture.sources.getValue(a.snapshot.id).pcm.send(ByteArray(1920))
        withTimeout(3000) { blocked.entered.await() }
        val stopping = async { a.stop() }
        try {
            withTimeout(3000) { while (a.snapshot.state != BusinessInstanceState.Stopping) yield() }
            assertFalse(stopping.isCompleted)
            assertEquals(0, blocked.releases)
            assertEquals(0, fixture.sources.getValue(a.snapshot.id).releases)
            fixture.sources.getValue(b.snapshot.id).pcm.send(ByteArray(1920))
            withTimeout(3000) { fixture.channels.getValue(b.snapshot.id).sent.receive() }
        } finally {
            blocked.writeGate.complete(Unit)
            withTimeout(3000) { stopping.await() }
            b.stop(); fixture.unload()
        }
    }

    private class Source : IAudioPcmSource {
        override suspend fun awaitReady() { }
        val pcm = Channel<ByteArray>(Channel.UNLIMITED)
        var releases = 0
        override fun frames(): Flow<ByteArray> = pcm.receiveAsFlow()
    }
    private class Lane(request: BusinessInstanceRequest, foreign: Boolean, val failRelease: Boolean) : IChannelLease {
        override val ownerId = if (foreign) BusinessInstanceId.new() else request.id
        override val generation = request.generation
        override val sessionId = SessionId.parse(request.id.value.toString())
        override val channelId = ChannelId.parse("audio/primary")
        val sent = Channel<ByteArray>(Channel.UNLIMITED)
        var holdWrite = false
        val entered = CompletableDeferred<Unit>()
        val writeGate = CompletableDeferred<Unit>()
        var releases = 0
        override suspend fun send(payload: ByteArray) {
            if (holdWrite) withContext(NonCancellable) { entered.complete(Unit); writeGate.await() }
            sent.send(payload.copyOf())
        }
        override suspend fun updateLocalProperties(properties: ChannelProperties) { }
        override fun watchPeerProperties(): Flow<ChannelProperties> = flowOf(ChannelProperties(listOf(ChannelProperty("audio.route-ack", "1"))))
        override fun receive(): Flow<ByteArray> = emptyFlow()
        override suspend fun release() { releases++; if (failRelease) error("injected cleanup failure") }
    }
    private class Fixture(val foreignChannel: Boolean = false, val failRelease: Boolean = false, val missingChannel: Boolean = false, clock: () -> Long = System::nanoTime) {
        val plugin = AudioPlugin(clock)
        val root = OwnedResourceScope()
        val sources = java.util.concurrent.ConcurrentHashMap<BusinessInstanceId, Source>()
        val channels = java.util.concurrent.ConcurrentHashMap<BusinessInstanceId, Lane>()
        var serviceReleases = 0
        suspend fun load() = plugin.initialize(object : IPluginContext {
            override val pluginId = AudioPlugin.declaration.id
            override val instanceId = PluginInstanceId.new()
            override val resources = root
            override val services = resolver(null)
        })
        suspend fun unload() = plugin.release()
        fun owner() = BusinessInstanceController(plugin, BusinessInstanceId.new(), BusinessScope.forPeer(PeerId.parse("test-peer"))) { request, _ -> resolver(request) }
        fun resolver(request: BusinessInstanceRequest?) = object : IServiceResolver {
            override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> {
                checkNotNull(request)
                if (missingChannel && capability == AudioPlugin.channelFactory) error("approved protocol channel not available")
                val service: Any = when (capability) {
                    AudioPlugin.channelFactory -> object : IChannelFactory {
                        override suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease {
                            assertEquals("audio/primary", channel.value); assertEquals(AudioPlugin.sendCapability, purpose); assertEquals(ChannelFlowDirection.SendOnly, direction)
                            return Lane(request, foreignChannel, failRelease).also { channels[request.id] = it }
                        }
                        override suspend fun openMessages(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelMessageLease = error("Audio sender needs no receive metadata")
                    }
                    AudioPlugin.pcmSource -> Source().also { sources[request.id] = it }
                    else -> error("unexpected service")
                }
                return object : IServiceLease<T> {
                    override val service: T = contract.cast(service)
                    override suspend fun release() { serviceReleases++; if (service is Source) service.releases++ }
                }
            }
        }
    }
}
