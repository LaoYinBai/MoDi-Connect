package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.HostIdentityCrypto
import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.plugins.audio.AudioPlugin
import com.modi.connect.plugins.audio.IAudioPcmSource
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import com.modi.connect.state.*
import io.github.jaredmdobson.OpusDecoder
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.file.Files
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.spec.GCMParameterSpec
import kotlin.math.PI
import kotlin.math.sin
import kotlin.math.sqrt

class CandidateMultiChannelAudioTest {
    @Test fun multiChannelDuplexCompanionAndRealAudioSendingInstanceCoexistAndStoppingAudioKeepsOtherLease() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        for (mode in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-multichannel-").toFile()
            try {
                val leftRoot = File(root, "left")
                val rightRoot = File(root, "right")
                val leftIdentity = createIdentity(leftRoot)
                val rightIdentity = createIdentity(rightRoot)
                val provider = TransportProviderId.parse("community.test")
                val endpoint = TransportEndpoint.parse("fixture:multichannel")
                val network = TestNetwork(provider, mode)
                val startNano = System.nanoTime()
                val nowUs = { (System.nanoTime() - startNano) / 1_000 + 1 }

                NextCoreStateStore.openBound(leftRoot, leftIdentity, HostIdentityCrypto::initialPeerId).use { leftState ->
                    NextCoreStateStore.openBound(rightRoot, rightIdentity, HostIdentityCrypto::initialPeerId).use { rightState ->
                        val leftStack = MultiChannelStack(leftState, leftIdentity, network, sender = true, nowUs)
                        val rightStack = MultiChannelStack(rightState, rightIdentity, network, sender = false, nowUs)
                        try {
                            leftStack.initialize()
                            rightStack.initialize()

                            withTimeout(20_000) {
                                val accepted = Channel<ProtocolSessionOwner>(Channel.UNLIMITED)
                                val listening = launch {
                                    rightStack.connections.listen(rightStack.caller, provider) { accepted.trySend(it) }
                                }
                                rightStack.transport.awaitListening()
                                try {
                                    val invitation = rightStack.connections.prepareInvitation(
                                        rightStack.caller, rightStack.localPeer, listOf(provider))
                                    val confirmation = leftStack.connections.confirmInvitation(
                                        leftStack.caller, invitation.document.presentation, ProtocolInvitationEndpoint(provider, endpoint))
                                    val leftSession = leftStack.connections.connectInvitation(
                                        leftStack.caller, confirmation, invitation.document.presentation)
                                    val rightSession = accepted.receive()
                                    val capScope = OwnedResourceScope()
                                    try {
                                        // Before capability publication, companion profile must not be exposed.
                                        assertNull(leftSession.getCompanionSession())
                                        assertNull(rightSession.getCompanionSession())

                                        leftSession.publishLocalCapabilities({
                                            listOf(
                                                ProvidedService(CapabilityId.parse("business.audio.send"), "0.1.0"),
                                                ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"),
                                            )
                                        }, capScope)
                                        rightSession.publishLocalCapabilities({
                                            listOf(
                                                ProvidedService(CapabilityId.parse("business.audio.receive"), "0.1.0"),
                                                ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"),
                                            )
                                        }, capScope)

                                        waitCapability(leftSession, "business.audio.receive")
                                        waitCapability(leftSession, "sample.peer")
                                        waitCapability(leftSession, "plugin.install-coordination")
                                        waitCapability(rightSession, "business.audio.send")
                                        waitCapability(rightSession, "sample.peer")
                                        waitCapability(rightSession, "plugin.install-coordination")

                                        // 1. Companion Session bidirectional verification over 0.2.0 native wire.
                                        val leftCompanion = checkNotNull(leftSession.getCompanionSession())
                                        val rightCompanion = checkNotNull(rightSession.getCompanionSession())
                                        assertEquals(leftSession.getSnapshot().binding, leftCompanion.binding)
                                        assertEquals(rightSession.getSnapshot().binding, rightCompanion.binding)

                                        val leftEvents = Channel<ProtocolCompanionEvent>(Channel.UNLIMITED)
                                        val rightEvents = Channel<ProtocolCompanionEvent>(Channel.UNLIMITED)
                                        val leftReader = launch { leftCompanion.receiveEvents().collect { leftEvents.trySend(it) } }
                                        val rightReader = launch { rightCompanion.receiveEvents().collect { rightEvents.trySend(it) } }
                                        try {
                                            val companionPlugin = PluginId.parse("community.companion")
                                            val req1 = ProtocolCompanionRequest(
                                                leftCompanion.binding, UUID.randomUUID(), companionPlugin,
                                                "https://github.com/community/plugin",
                                                listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.companion"), "^0.1.0", companionPlugin)))
                                            leftCompanion.sendRequest(req1)
                                            val receivedReq1 = rightEvents.receive() as ProtocolCompanionRequest
                                            assertEquals(rightCompanion.binding, receivedReq1.binding)
                                            assertEquals(req1.requestId, receivedReq1.requestId)
                                            assertEquals(companionPlugin, receivedReq1.pluginId)
                                            assertEquals("https://github.com/community/plugin", receivedReq1.source)
                                            assertEquals(req1.requirements, receivedReq1.requirements)

                                            rightCompanion.sendDecision(ProtocolCompanionDecision(rightCompanion.binding, req1.requestId, PluginCompanionPhase.AwaitingConsent))
                                            val receivedDec1 = leftEvents.receive() as ProtocolCompanionDecision
                                            assertEquals(leftCompanion.binding, receivedDec1.binding)
                                            assertEquals(req1.requestId, receivedDec1.requestId)
                                            assertEquals(PluginCompanionPhase.AwaitingConsent, receivedDec1.phase)

                                            val req2 = ProtocolCompanionRequest(
                                                rightCompanion.binding, UUID.randomUUID(), companionPlugin,
                                                "https://github.com/community/reverse-plugin",
                                                listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.reverse"), "^0.1.0", companionPlugin)))
                                            rightCompanion.sendRequest(req2)
                                            val receivedReq2 = leftEvents.receive() as ProtocolCompanionRequest
                                            assertEquals(leftCompanion.binding, receivedReq2.binding)
                                            assertEquals(req2.requestId, receivedReq2.requestId)

                                            // 2. Open concurrent Duplex SDK channel ("sample/primary") AND real AudioSendingInstance ("audio/primary").
                                            val leftPeerInst = leftStack.host.createBusiness(SamplePeerPlugin.id, BusinessScope.forPeer(rightStack.localPeer))
                                            val rightPeerInst = rightStack.host.createBusiness(SamplePeerPlugin.id, BusinessScope.forPeer(leftStack.localPeer))
                                            val bindLP = leftStack.channels.bind(leftStack.peerPluginInstance, requestOf(leftPeerInst), leftSession)
                                            val bindRP = rightStack.channels.bind(rightStack.peerPluginInstance, requestOf(rightPeerInst), rightSession)
                                            try {
                                                coroutineScope {
                                                    launch { leftPeerInst.start() }
                                                    launch { rightPeerInst.start() }
                                                }
                                                val leftDuplex = leftStack.peerPlugin.lanes.getValue(leftPeerInst.snapshot.id)
                                                val rightDuplex = rightStack.peerPlugin.lanes.getValue(rightPeerInst.snapshot.id)

                                                val rightAudioInst = rightStack.host.createBusiness(AudioReceiverVerifierPlugin.id, BusinessScope.forPeer(leftStack.localPeer))
                                                val bindRA = rightStack.channels.bind(rightStack.audioReceiverInstance, requestOf(rightAudioInst), rightSession)
                                                val leftAudioInst = leftStack.host.createBusiness(AudioPlugin.declaration.id, BusinessScope.forPeer(rightStack.localPeer))
                                                val leftAudioReq = requestOf(leftAudioInst)
                                                val bindLA = leftStack.channels.bind(leftStack.audioSenderInstance, leftAudioReq, leftSession)
                                                try {
                                                    val startingRightAudio = async { rightAudioInst.start() }
                                                    leftAudioInst.start()
                                                    startingRightAudio.await()

                                                    // Feed 12 frames (240ms) of synthetic deterministic 48 kHz 440 Hz sine PCM into real AudioSendingInstance!
                                                    val source = leftStack.pcmPlatform.sources.getValue(leftAudioInst.snapshot.id)
                                                    repeat(12) { frame -> source.pcm.send(sinePcmFrame(frame)) }

                                                    waitUntil { rightStack.audioReceiver.decodedFrames.get() >= 6 }
                                                    val sendMetrics = checkNotNull(leftStack.audioSender.getMetrics(leftAudioReq))
                                                    assertTrue("Expected capturedFrames >= 6, got ${sendMetrics.capturedFrames}", sendMetrics.capturedFrames >= 6)
                                                    assertTrue("Expected encodedPackets >= 6, got ${sendMetrics.encodedPackets}", sendMetrics.encodedPackets >= 6)
                                                    assertTrue("Expected sentPackets >= 6, got ${sendMetrics.sentPackets}", sendMetrics.sentPackets >= 6)
                                                    assertTrue("Expected AudioSendMetrics.isSending == true", sendMetrics.isSending)
                                                    assertTrue("Expected decoded sine RMS > 100, got ${rightStack.audioReceiver.lastRms.get()}", rightStack.audioReceiver.lastRms.get() > 100.0)

                                                    // Verify concurrent Duplex channel properties + bidirectional sequenced messages while audio is active.
                                                    leftDuplex.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("sample.role", "initiator"))))
                                                    rightDuplex.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("sample.role", "responder"))))
                                                    assertEquals("initiator", rightDuplex.watchPeerProperties().first().values.single { it.name == "sample.role" }.value)
                                                    assertEquals("responder", leftDuplex.watchPeerProperties().first().values.single { it.name == "sample.role" }.value)

                                                    val ping1 = "android-duplex-ping-while-audio-active".encodeToByteArray()
                                                    val pong1 = "android-duplex-pong-while-audio-active".encodeToByteArray()
                                                    leftDuplex.send(ping1)
                                                    rightDuplex.send(pong1)
                                                    val gotPing1 = rightDuplex.receiveMessages().first()
                                                    val gotPong1 = leftDuplex.receiveMessages().first()
                                                    assertArrayEquals(ping1, gotPing1.payload)
                                                    assertEquals(ChannelSequence.from(1uL, 64), gotPing1.sequence)
                                                    assertArrayEquals(pong1, gotPong1.payload)
                                                    assertEquals(ChannelSequence.from(1uL, 64), gotPong1.sequence)

                                                    // 3. Shared-Session Isolation: stop AudioSendingInstance + audio/primary; Session + Duplex + Companion stay alive!
                                                    leftAudioInst.stop()
                                                    rightAudioInst.stop()
                                                    assertEquals(ProtocolSessionPhase.Authenticated, leftSession.getSnapshot().phase)
                                                    assertEquals(ProtocolSessionPhase.Authenticated, rightSession.getSnapshot().phase)
                                                    assertEquals(0, network.closes.get())

                                                    val ping2 = "android-duplex-ping-after-audio-stopped".encodeToByteArray()
                                                    val pong2 = "android-duplex-pong-after-audio-stopped".encodeToByteArray()
                                                    leftDuplex.send(ping2)
                                                    rightDuplex.send(pong2)
                                                    val gotPing2 = rightDuplex.receiveMessages().first()
                                                    val gotPong2 = leftDuplex.receiveMessages().first()
                                                    assertArrayEquals(ping2, gotPing2.payload)
                                                    assertEquals(ChannelSequence.from(2uL, 64), gotPing2.sequence)
                                                    assertArrayEquals(pong2, gotPong2.payload)
                                                    assertEquals(ChannelSequence.from(2uL, 64), gotPong2.sequence)

                                                    leftCompanion.sendDecision(ProtocolCompanionDecision(leftCompanion.binding, req2.requestId, PluginCompanionPhase.Declined))
                                                    val receivedDec2 = rightEvents.receive() as ProtocolCompanionDecision
                                                    assertEquals(req2.requestId, receivedDec2.requestId)
                                                    assertEquals(PluginCompanionPhase.Declined, receivedDec2.phase)
                                                } finally {
                                                    bindLA.close()
                                                    bindRA.close()
                                                }
                                                leftPeerInst.stop()
                                                rightPeerInst.stop()
                                            } finally {
                                                bindLP.close()
                                                bindRP.close()
                                            }
                                        } finally {
                                            leftReader.cancelAndJoin()
                                            rightReader.cancelAndJoin()
                                        }
                                    } finally {
                                        capScope.stop()
                                        invitation.release()
                                        coroutineScope { launch { leftSession.close() }; launch { rightSession.close() } }
                                    }
                                } finally {
                                    listening.cancelAndJoin()
                                }
                            }
                        } finally {
                            try { rightStack.shutdown() } finally { leftStack.shutdown() }
                        }
                    }
                }
            } finally {
                check(root.deleteRecursively())
            }
        }
    }

    private fun sinePcmFrame(frameIndex: Int): ByteArray {
        val samples = 960
        val buffer = ByteBuffer.allocate(samples * 2).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until samples) {
            val phase = 2.0 * PI * 440.0 * (frameIndex * samples + i) / 48_000.0
            buffer.putShort((sin(phase) * 12_000.0).toInt().toShort())
        }
        return buffer.array()
    }

    private fun requestOf(controller: BusinessInstanceController) =
        BusinessInstanceRequest(controller.snapshot.id, controller.snapshot.scope, controller.snapshot.generation)

    private suspend fun waitCapability(session: ProtocolSessionOwner, expected: String) {
        while (session.getSnapshot().peerCapabilities.none { it.capabilityId.value == expected }) delay(15)
    }

    private suspend fun waitUntil(predicate: suspend () -> Boolean) {
        while (!predicate()) delay(15)
    }

    private fun createIdentity(root: File): ProtectedLocalIdentity {
        root.mkdirs()
        val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        return ProtectedLocalIdentity(root, protect = { secret ->
            val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key) }
            cipher.iv + cipher.doFinal(secret)
        }, unprotect = { blob ->
            Cipher.getInstance("AES/GCM/NoPadding").run {
                init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, blob, 0, 12))
                doFinal(blob, 12, blob.size - 12)
            }
        }, derivePublicKey = HostIdentityCrypto::publicKey, signExact = HostIdentityCrypto::sign)
    }

    private class MultiChannelStack(
        state: NextCoreStateStore,
        identity: ProtectedLocalIdentity,
        network: TestNetwork,
        sender: Boolean,
        nowUs: () -> Long,
    ) {
        val localPeer = PeerId.parse(state.getSnapshot().localPeer)
        val caller = PluginInstanceId.new()
        val peers = PeerDirectory(StatePeerMemoryStore(state))
        private val registry = SessionRegistry(localPeer)
        private val pool = ConnectionLeasePool(registry)
        val protocol = ApprovedProtocolPlugin(localPeer, SimpleAuthority(state, identity), nowUs)
        lateinit var host: PluginRuntimeHost
        val transports = TransportRuntime { it == caller || host.isCurrentPlugin(it) }
        val sessions = SessionDirectoryPlugin(registry, pool, protocol,
            { host.snapshots.single { it.id.value == "core.protocol" }.instanceId })
        val connections = ConfirmedConnectionDispatcher(peers, transports, pool, sessions, protocol,
            confirmInvitation = peers::confirmInvitationTarget) { it == caller || host.isCurrentPlugin(it) }
        val channels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, { _, purpose, snap ->
            purpose.value in setOf("sample.peer", "business.audio.send", "business.audio.receive") &&
                snap.phase == ProtocolSessionPhase.Authenticated
        })
        val peerPlugin = SamplePeerPlugin()
        val audioSender = AudioPlugin()
        val pcmPlatform = SyntheticPcmPlatformPlugin()
        val audioReceiver = AudioReceiverVerifierPlugin()
        val transport = TestTransport(network)

        val peerPluginInstance get() = host.snapshots.single { it.id == SamplePeerPlugin.id }.instanceId
        val audioSenderInstance get() = host.snapshots.single { it.id == AudioPlugin.declaration.id }.instanceId
        val audioReceiverInstance get() = host.snapshots.single { it.id == AudioReceiverVerifierPlugin.id }.instanceId

        init {
            val transportManifest = PluginManifest(PluginId.parse("test.transport"), "modi.test", "0.1.0", "*", roles = listOf(PluginRole.Transport))
            val defs = mutableListOf(
                HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
                HostPluginDefinition(TransportRuntime.declaration, { transports }),
                HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { connections }),
                HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { channels }),
                HostPluginDefinition(SamplePeerPlugin.declaration, { peerPlugin }),
                HostPluginDefinition(transportManifest, { transport }, attachNative = { p, r -> transports.attach(transportManifest, p, r) }),
            )
            if (sender) {
                defs += HostPluginDefinition(SyntheticPcmPlatformPlugin.declaration, { pcmPlatform })
                defs += HostPluginDefinition(AudioPlugin.declaration, { audioSender })
            } else {
                defs += HostPluginDefinition(AudioReceiverVerifierPlugin.declaration, { audioReceiver })
            }
            host = PluginRuntimeHost(defs)
        }

        suspend fun initialize() = host.initialize()
        suspend fun shutdown() {
            try { host.shutdown() }
            finally { peers.close() }
        }
    }

    private class SamplePeerPlugin : IPlugin, IBusinessPlugin {
        companion object {
            val id = PluginId.parse("community.sample.peer")
            val capability = CapabilityId.parse("sample.peer")
            val declaration = PluginManifest(id, "community.test", "0.1.0", "*",
                roles = listOf(PluginRole.Business),
                providedCapabilities = listOf(capability),
                serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")))
        }
        val lanes = ConcurrentHashMap<BusinessInstanceId, IChannelMessageLease>()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            private var factory: IServiceLease<IChannelFactory>? = null
            private var lane: IChannelMessageLease? = null
            @Volatile override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope, context.request.generation, BusinessInstanceState.Created)
                private set
            override suspend fun start() {
                factory = context.services.acquire(BusinessChannelServicesPlugin.factoryCapability, IChannelFactory::class.java)
                lane = factory!!.service.openMessages(ChannelId.parse("sample/primary"), capability, ChannelFlowDirection.Duplex)
                lanes[context.request.id] = lane!!
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            }
            override suspend fun stop() {
                lanes.remove(context.request.id)
                lane?.release()
                factory?.release()
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class SyntheticPcmPlatformPlugin : IPlugin, IServicePlugin {
        companion object {
            val declaration = PluginManifest(PluginId.parse("test.audio.pcm"), "modi.test", "0.1.0", "*",
                roles = listOf(PluginRole.CoreService),
                providedServices = listOf(ProvidedService(AudioPlugin.pcmSource, "0.1.0")))
        }
        class Source : IAudioPcmSource {
            val pcm = Channel<ByteArray>(Channel.UNLIMITED)
            override val route: Int = 1
            override suspend fun awaitReady() = Unit
            override fun frames(): Flow<ByteArray> = pcm.receiveAsFlow()
        }
        val sources = ConcurrentHashMap<BusinessInstanceId, Source>()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(AudioPlugin.pcmSource, IAudioPcmSource::class.java) { binding ->
                val req = checkNotNull(binding.business)
                Source().also { sources[req.id] = it }
            }
        }
    }

    private class AudioReceiverVerifierPlugin : IPlugin, IBusinessPlugin {
        companion object {
            val id = PluginId.parse("test.audio.receiver")
            val capability = CapabilityId.parse("business.audio.receive")
            val declaration = PluginManifest(id, "modi.test", "0.1.0", "*",
                roles = listOf(PluginRole.Business),
                providedCapabilities = listOf(capability),
                serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")))
        }
        val decodedFrames = AtomicInteger()
        val lastRms = AtomicReference(0.0)
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            private var factory: IServiceLease<IChannelFactory>? = null
            private var lane: IChannelMessageLease? = null
            private var work: IOwnedWork? = null
            @Volatile override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope, context.request.generation, BusinessInstanceState.Created)
                private set
            override suspend fun start() {
                factory = context.services.acquire(BusinessChannelServicesPlugin.factoryCapability, IChannelFactory::class.java)
                val opened = factory!!.service.openMessages(ChannelId.parse("audio/primary"), capability, ChannelFlowDirection.ReceiveOnly)
                lane = opened
                val props = opened.watchPeerProperties().first { p -> p.values.any { it.name == "audio.route" } }
                val route = props.values.single { it.name == "audio.route" }.value
                opened.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route-ack", route))))
                val decoder = OpusDecoder(48_000, 1)
                val pcmOut = ShortArray(960)
                var expectedSeq = 1uL
                work = context.resources.launch {
                    opened.receiveMessages().collect { msg ->
                        assertEquals(ChannelSequence.from(expectedSeq, 64), msg.sequence)
                        expectedSeq++
                        val count = decoder.decode(msg.payload, 0, msg.payload.size, pcmOut, 0, pcmOut.size, false)
                        if (count > 0) {
                            var sum = 0.0
                            for (i in 0 until count) sum += pcmOut[i].toDouble() * pcmOut[i].toDouble()
                            lastRms.set(sqrt(sum / count))
                            decodedFrames.incrementAndGet()
                        }
                    }
                }
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            }
            override suspend fun stop() {
                work?.requestCancel()
                try { work?.awaitCompletion() } catch (_: CancellationException) { }
                lane?.release()
                factory?.release()
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class SimpleAuthority(private val store: NextCoreStateStore, private val identity: ProtectedLocalIdentity) : IProtocolAdmissionAuthority {
        override fun readPublicKey() = identity.readPublicKey()
        override fun sign(publicKey: ByteArray, exactMessage: ByteArray) = identity.sign(publicKey, exactMessage)
        override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long) =
            evaluate(use.verifiedPeer) != null && store.tryConsumeQrInvitation(
                QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, 1, use.expiresAtUnixSeconds), nowUnixSeconds)
        override fun evaluate(verifiedPeer: PeerId): Long? = store.getSnapshot().revision.coerceAtLeast(1)
        override fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))? {
            val pending = store.stageLongTermAdmission(StoredAdmission(evidence.instance, evidence.logicalSession,
                evidence.localPeer.value, evidence.verifiedPeer.value, evidence.identityAlgorithm, evidence.publicKey,
                evidence.bindingDigest, evidence.mechanismDigest, evidence.authorization, evidence.revision,
                evidence.deadline, evidence.permissionDigest, false))
            return { store.confirmLongTermAdmission(pending); { store.isCurrentConfirmedAdmission(pending) } }
        }
    }

    private class TestNetwork(provider: TransportProviderId, mode: TransportDeliveryMode) {
        val descriptor = TransportProviderDescriptor(provider, mode, 1200)
        val closes = AtomicInteger()
        private val listener = AtomicReference<TestTransport?>(null)
        fun setListener(t: TestTransport?) = listener.set(t)
        fun requireListener(): TestTransport = listener.get() ?: throw IOException("No listener")
    }

    private class TestTransport(private val network: TestNetwork) : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener {
        @Volatile var incoming: Channel<ITransportConnection>? = null
        @Volatile private var ready = CompletableDeferred<Unit>()
        override val descriptor get() = network.descriptor
        suspend fun awaitListening() = ready.await()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() { network.setListener(null); incoming?.close() }
        override suspend fun prepareLocalEndpoints() = listOf(TransportEndpoint.parse("fixture:multichannel"))
        override fun accept(): Flow<ITransportConnection> = flow {
            val ch = Channel<ITransportConnection>(Channel.UNLIMITED)
            incoming = ch
            network.setListener(this@TestTransport)
            ready.complete(Unit)
            try { emitAll(ch.receiveAsFlow()) }
            finally { network.setListener(null); ready = CompletableDeferred() }
        }
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
            val client = DuplexWire(network)
            val server = DuplexWire(network)
            client.other = server
            server.other = client
            checkNotNull(network.requireListener().incoming).send(server)
            return client
        }
    }

    private class DuplexWire(private val network: TestNetwork) : ITransportConnection {
        private val inbound = Channel<ByteArray>(Channel.UNLIMITED)
        lateinit var other: DuplexWire
        override val id = ConnectionId.new()
        override val descriptor get() = network.descriptor
        @Volatile override var state = TransportConnectionState.Connected
            private set
        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            if (state != TransportConnectionState.Connected) throw IOException("Closed")
            if (descriptor.deliveryMode == TransportDeliveryMode.ByteStream && payload.size > 13) {
                other.inbound.send(payload.copyOfRange(0, 13))
                other.inbound.send(payload.copyOfRange(13, payload.size))
            } else other.inbound.send(payload.copyOf())
            return TransportSendReceipt(payload.size)
        }
        override fun receive(): Flow<ByteArray> = inbound.receiveAsFlow()
        override suspend fun close() {
            network.closes.incrementAndGet()
            state = TransportConnectionState.Closed
            inbound.close()
            other.inbound.close()
        }
    }
}
