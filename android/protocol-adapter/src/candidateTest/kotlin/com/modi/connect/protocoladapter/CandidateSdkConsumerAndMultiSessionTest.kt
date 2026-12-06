package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.HostIdentityCrypto
import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.transports.*
import com.modi.connect.core.trust.*
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.peers.PeerDirectoryPlugin
import com.modi.connect.plugins.audio.AudioPlugin
import com.modi.connect.plugins.audio.IAudioPcmSource
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import com.modi.connect.state.*
import io.github.jaredmdobson.OpusDecoder
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import java.util.zip.ZipFile
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.spec.GCMParameterSpec
import kotlin.math.PI
import kotlin.math.sin

class CandidateSdkConsumerAndMultiSessionTest {
    @Test fun publicUiCommandsRunSamplePeerPluginAndEnforceIdleCloseGuards() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        assertEquals("0.1.29", PluginApiMetadata.version)
        assertEquals(1, PluginApiMetadata.abiEpoch)

        val packagesEnv = System.getenv("MODI_ANDROID_SAMPLE_PACKAGES")
        if (!packagesEnv.isNullOrBlank() && File(packagesEnv).isDirectory) {
            for (name in listOf("local", "provider", "peer")) {
                val zipFile = File(packagesEnv, "$name.zip")
                assertTrue("Expected built Android package ${zipFile.absolutePath}", zipFile.isFile)
                ZipFile(zipFile).use { zip ->
                    val manifestEntry = checkNotNull(zip.getEntry("plugin.json"))
                    val payloadEntry = checkNotNull(zip.getEntry("plugin.jar"))
                    val manifestText = zip.getInputStream(manifestEntry).bufferedReader(Charsets.UTF_8).readText()
                    assertTrue(manifestText.contains("\"id\": \"sample.$name\"") || manifestText.contains("\"id\":\"sample.$name\""))
                    assertTrue(manifestText.contains("\"platform\": \"android-dex\"") || manifestText.contains("\"platform\":\"android-dex\""))
                    val expectedSize = Regex("\"size\"\\s*:\\s*(\\d+)").find(manifestText)!!.groupValues[1].toLong()
                    val expectedSha = Regex("\"sha256\"\\s*:\\s*\"([0-9A-Fa-f]{64})\"").find(manifestText)!!.groupValues[1]
                    val payloadBytes = zip.getInputStream(payloadEntry).readBytes()
                    val sha = MessageDigest.getInstance("SHA-256").digest(payloadBytes).joinToString("") { "%02x".format(it) }
                    assertEquals(expectedSize, payloadBytes.size.toLong())
                    assertTrue(sha.equals(expectedSha, ignoreCase = true))
                }
            }
        }

        for (mode in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-sdk-consumer-").toFile()
            try {
                val provider = TransportProviderId.parse("community.test")
                val network = ConsumerNetwork(provider, mode)
                val startNano = System.nanoTime()
                val nowUs = { (System.nanoTime() - startNano) / 1_000 + 1 }

                val leftId = createTestIdentity(File(root, "left"))
                val rightId = createTestIdentity(File(root, "right"))
                NextCoreStateStore.openBound(File(root, "left"), leftId, HostIdentityCrypto::initialPeerId).use { leftState ->
                    NextCoreStateStore.openBound(File(root, "right"), rightId, HostIdentityCrypto::initialPeerId).use { rightState ->
                        val left = PublicConsumerNode(leftState, leftId, network, nowUs)
                        val right = PublicConsumerNode(rightState, rightId, network, nowUs)
                        try {
                            left.initialize()
                            right.initialize()

                            withTimeout(25_000) {
                                val leftConnections: IPeerConnectionCommands = left.connectionsUi
                                val rightConnections: IPeerConnectionCommands = right.connectionsUi
                                val leftBusiness: IBusinessInstanceCommands = left.businessUi
                                val rightBusiness: IBusinessInstanceCommands = right.businessUi

                                assertTrue(leftConnections.getProviders().any { it.id == provider && it.deliveryMode == mode })

                                // 1. Without an authenticated session, starting sample.peer fails explicitly.
                                val unauthPeer = left.host.createBusiness(PluginId.parse("sample.peer"), BusinessScope.forPeer(right.localPeer))
                                val blocked = runCatching { unauthPeer.start() }.exceptionOrNull()
                                assertNotNull(blocked)
                                assertTrue(blocked is ServiceAccessException || blocked is ProtocolCapabilityUnavailableException || blocked is UnsupportedOperationException)
                                unauthPeer.stop()

                                // 2. Local sample.local business runs independently of peer sessions.
                                val localReq = leftBusiness.prepare(PluginId.parse("sample.local"), null)
                                assertEquals(BusinessInstanceState.Running, leftBusiness.start(localReq).state)

                                // 3. Authorize listener, create & read QR invitation, and connect via IPeerConnectionCommands.
                                val listening = launch { rightConnections.listen(provider) }
                                right.transport.awaitListening()
                                val invitation = rightConnections.createInvitation(listOf(provider))
                                try {
                                    val parsed = leftConnections.readInvitation(invitation.document.presentation)
                                    assertEquals(right.localPeer, parsed.expectedPeer)
                                    val selected = parsed.endpoints.single()

                                    val leftSnap = leftConnections.connectInvitation(invitation.document.presentation, selected)
                                    assertEquals(ProtocolSessionPhase.Authenticated, leftSnap.phase)

                                    while (rightConnections.getSessions().size != 1) delay(15)
                                    val rightSnap = rightConnections.getSessions().single()
                                    assertEquals(ProtocolSessionPhase.Authenticated, rightSnap.phase)

                                    withTimeout(4_000) {
                                        while (
                                            leftConnections.getSessions().single().peerCapabilities.none { it.capabilityId.value == "sample.peer" && it.contractVersion == "0.1.0" } ||
                                            rightConnections.getSessions().single().peerCapabilities.none { it.capabilityId.value == "sample.peer" && it.contractVersion == "0.1.0" }
                                        ) delay(15)
                                    }

                                    // 4. Start real SamplePlugins PeerPlugin on both sides via public IBusinessInstanceCommands!
                                    val leftPeerReq = leftBusiness.prepare(PluginId.parse("sample.peer"), leftSnap.binding.sessionId)
                                    val rightPeerReq = rightBusiness.prepare(PluginId.parse("sample.peer"), rightSnap.binding.sessionId)
                                    coroutineScope {
                                        val s1 = async { leftBusiness.start(leftPeerReq) }
                                        val s2 = async { rightBusiness.start(rightPeerReq) }
                                        s1.await(); s2.await()
                                    }

                                    while (
                                        left.readPeerPluginReceivedCount() < 1 ||
                                        right.readPeerPluginReceivedCount() < 1 ||
                                        left.readPeerPluginState() != "verified" ||
                                        right.readPeerPluginState() != "verified"
                                    ) delay(15)

                                    // 5. closeIdleSession returns false while sample.peer owns an active channel!
                                    assertFalse(leftConnections.closeIdleSession(leftSnap.binding.sessionId))

                                    assertEquals(BusinessInstanceState.Released, leftBusiness.stop(leftPeerReq).state)
                                    assertEquals(BusinessInstanceState.Released, rightBusiness.stop(rightPeerReq).state)
                                    assertTrue(leftBusiness.getSnapshots().any { it.id == localReq.id && it.state == BusinessInstanceState.Running })

                                    assertTrue(leftConnections.closeIdleSession(leftSnap.binding.sessionId))
                                    while (rightConnections.getSessions().isNotEmpty()) delay(15)

                                    assertEquals(BusinessInstanceState.Released, leftBusiness.stop(localReq).state)
                                } finally {
                                    invitation.close()
                                    listening.cancelAndJoin()
                                }
                            }
                        } finally {
                            left.shutdown()
                            right.shutdown()
                        }
                    }
                }
            } finally {
                root.deleteRecursively()
            }
        }
    }

    @Test fun candidate020SessionIsolatesBusinessFailuresBlocksHotSwapAndSurvivesUiClosure() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        for (mode in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-p17-4-isolation-").toFile()
            try {
                val provider = TransportProviderId.parse("community.test")
                val network = ConsumerNetwork(provider, mode)
                val startNano = System.nanoTime()
                val nowUs = { (System.nanoTime() - startNano) / 1_000 + 1 }

                val leftId = createTestIdentity(File(root, "left"))
                val rightId = createTestIdentity(File(root, "right"))
                NextCoreStateStore.openBound(File(root, "left"), leftId, HostIdentityCrypto::initialPeerId).use { leftState ->
                    NextCoreStateStore.openBound(File(root, "right"), rightId, HostIdentityCrypto::initialPeerId).use { rightState ->
                        val left = PublicConsumerNode(leftState, leftId, network, nowUs)
                        val right = PublicConsumerNode(rightState, rightId, network, nowUs)
                        try {
                            left.initialize()
                            right.initialize()

                            withTimeout(25_000) {
                                val uiPluginId = PluginId.parse("community.ui.isolation-probe")
                                val uiManifest = PluginManifest(
                                    id = uiPluginId,
                                    publisher = "community.test",
                                    version = "0.1.0",
                                    apiRange = "^0.1.28",
                                    roles = listOf(PluginRole.Ui),
                                    serviceDependencies = listOf(
                                        ServiceDependency(CapabilityId.parse("peer.updates"), "^0.1.0"),
                                        ServiceDependency(CapabilityId.parse("session.updates"), "^0.1.0"),
                                        ServiceDependency(CapabilityId.parse("trust.directory"), "^0.1.0"),
                                        ServiceDependency(CapabilityId.parse("trust.updates"), "^0.1.0"),
                                    ),
                                )
                                val uiProbe = IsolationUiProbePlugin()
                                left.host.registerExternal(HostPluginDefinition(uiManifest, { uiProbe }))
                                left.host.activateExternal(uiPluginId)

                                // Cached UI selection boolean never makes backend report an active session before real 0.2.0 authentication.
                                uiProbe.cachedUiSelectedBoolean = true
                                assertTrue(left.connectionsUi.getSessions().isEmpty())
                                assertTrue(left.trust.getSnapshot().activeSessions.isEmpty())

                                val listening = launch { right.connectionsUi.listen(provider) }
                                right.transport.awaitListening()
                                val invitation = right.connectionsUi.createInvitation(listOf(provider))
                                try {
                                    val parsed = left.connectionsUi.readInvitation(invitation.document.presentation)
                                    val selected = parsed.endpoints.single()
                                    val leftSession = left.connectionsUi.connectInvitation(invitation.document.presentation, selected)
                                    assertEquals(ProtocolSessionPhase.Authenticated, leftSession.phase)

                                    while (right.connectionsUi.getSessions().size != 1) delay(15)
                                    val rightSession = right.connectionsUi.getSessions().single()
                                    assertEquals(ProtocolSessionPhase.Authenticated, rightSession.phase)

                                    withTimeout(4_000) {
                                        while (
                                            left.connectionsUi.getSessions().single().peerCapabilities.none { it.capabilityId.value == "sample.peer" && it.contractVersion == "0.1.0" } ||
                                            right.connectionsUi.getSessions().single().peerCapabilities.none { it.capabilityId.value == "sample.peer" && it.contractVersion == "0.1.0" }
                                        ) delay(15)
                                    }

                                    val leftPeerReq = left.businessUi.prepare(PluginId.parse("sample.peer"), leftSession.binding.sessionId)
                                    val rightPeerReq = right.businessUi.prepare(PluginId.parse("sample.peer"), rightSession.binding.sessionId)
                                    coroutineScope {
                                        val s1 = async { left.businessUi.start(leftPeerReq) }
                                        val s2 = async { right.businessUi.start(rightPeerReq) }
                                        s1.await(); s2.await()
                                    }

                                    while (
                                        left.readPeerPluginReceivedCount() < 1 ||
                                        right.readPeerPluginReceivedCount() < 1 ||
                                        left.readPeerPluginState() != "verified" ||
                                        right.readPeerPluginState() != "verified"
                                    ) delay(15)

                                    left.trust.notifyExternalStateChanged()
                                    val activeProjection = left.trust.getSnapshot().activeSessions.single()
                                    assertEquals(leftSession.binding.sessionId, activeProjection.sessionId)
                                    assertTrue(activeProjection.isAuthenticated)
                                    assertEquals(1, activeProjection.activeChannelCount)

                                    val directTrustSub = left.trust.subscribe(uiProbe)
                                    while (uiProbe.observedTrustSnapshots.get() < 1) delay(15)

                                    // 1. Business plugin dependency failure & runtime failure affect ONLY the dependent business!
                                    val missingDepManifest = PluginManifest(
                                        id = PluginId.parse("community.broken-dep"),
                                        publisher = "community.test",
                                        version = "0.1.0",
                                        apiRange = "^0.1.28",
                                        roles = listOf(PluginRole.Business),
                                        serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("missing.nonexistent"), "^1.0.0")),
                                    )
                                    assertTrue(PluginVersionCompatibility.check(missingDepManifest, left.host.declarations, PluginApiMetadata.version).isNotEmpty())
                                    left.host.registerExternal(HostPluginDefinition(missingDepManifest, { ThrowingBusinessPlugin() }))
                                    val depErr = runCatching { left.host.activateExternal(missingDepManifest.id) }.exceptionOrNull()
                                    assertTrue(depErr is ServiceAccessException)

                                    val throwingManifest = PluginManifest(
                                        id = PluginId.parse("community.throwing-business"),
                                        publisher = "community.test",
                                        version = "0.1.0",
                                        apiRange = "^0.1.28",
                                        roles = listOf(PluginRole.Business),
                                    )
                                    left.host.registerExternal(HostPluginDefinition(throwingManifest, { ThrowingBusinessPlugin() }))
                                    left.host.activateExternal(throwingManifest.id)
                                    val failingReq = left.businessUi.prepare(throwingManifest.id, null)
                                    val startErr = runCatching { left.businessUi.start(failingReq) }.exceptionOrNull()
                                    assertTrue(startErr is IllegalStateException)
                                    assertTrue(left.businessUi.getSnapshots().any { it.id == failingReq.id && it.state == BusinessInstanceState.StartFailed })

                                    assertEquals(ProtocolSessionPhase.Authenticated, left.connectionsUi.getSessions().single().phase)
                                    assertTrue(left.businessUi.getSnapshots().any { it.id == leftPeerReq.id && it.state == BusinessInstanceState.Running })
                                    assertFalse(left.connectionsUi.closeIdleSession(leftSession.binding.sessionId))

                                    // 2. Restart-required CoreService and Transport plugins reject runtime hot-swap while 0.2.0 session stays intact!
                                    assertNotNull(runCatching { left.host.deactivateExternal(TrustCorePlugin.declaration.id) }.exceptionOrNull())
                                    assertNotNull(runCatching { left.host.deactivateExternal(SessionDirectoryPlugin.declaration.id) }.exceptionOrNull())

                                    val hotTransportManifest = PluginManifest(
                                        id = PluginId.parse("community.hot-transport"),
                                        publisher = "community.test",
                                        version = "0.1.0",
                                        apiRange = "^0.1.28",
                                        roles = listOf(PluginRole.Transport),
                                    )
                                    left.host.registerExternal(HostPluginDefinition(hotTransportManifest, {
                                        object : IPlugin, ITransport {
                                            override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("community.hot-transport"), mode, 1200)
                                            override suspend fun initialize(context: IPluginContext) = Unit
                                            override suspend fun release() = Unit
                                        }
                                    }))
                                    assertTrue(left.host.snapshots.any { it.id == hotTransportManifest.id && it.state == PluginRuntimeState.PendingRestart })
                                    assertNotNull(runCatching { left.host.activateExternal(hotTransportManifest.id) }.exceptionOrNull())
                                    assertNotNull(runCatching {
                                        left.host.replaceReleasedExternal(HostPluginDefinition(hotTransportManifest, {
                                            object : IPlugin, ITransport {
                                                override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("community.hot-transport"), mode, 1200)
                                                override suspend fun initialize(context: IPluginContext) = Unit
                                                override suspend fun release() = Unit
                                            }
                                        }))
                                    }.exceptionOrNull())
                                    assertNotNull(runCatching { left.host.deactivateExternal(left.transport.declaration.id) }.exceptionOrNull())
                                    assertEquals(ProtocolSessionPhase.Authenticated, left.connectionsUi.getSessions().single().phase)

                                    // 3. Closing UI plugin & disposing UI subscriptions does NOT stop backend 0.2.0 session or channels!
                                    uiProbe.cachedUiSelectedBoolean = false
                                    val revokedTrustUpdates = checkNotNull(uiProbe.trustUpdatesProxy)
                                    directTrustSub.close()
                                    left.host.deactivateExternal(uiPluginId)

                                    assertTrue(left.host.snapshots.any { it.id == uiPluginId && it.state == PluginRuntimeState.Released })
                                    assertThrows(ServiceAccessException::class.java) { revokedTrustUpdates.getStatus() }

                                    assertEquals(ProtocolSessionPhase.Authenticated, left.connectionsUi.getSessions().single().phase)
                                    assertEquals(ProtocolSessionPhase.Authenticated, right.connectionsUi.getSessions().single().phase)
                                    val afterUiClose = left.trust.getSnapshot().activeSessions.single()
                                    assertTrue(afterUiClose.isAuthenticated)
                                    assertEquals(1, afterUiClose.activeChannelCount)
                                    assertFalse(left.connectionsUi.closeIdleSession(leftSession.binding.sessionId))

                                    // Verify fresh channel exchange on the same unbroken 0.2.0 session after UI closure!
                                    val leftBefore = left.readPeerPluginReceivedCount()
                                    val rightBefore = right.readPeerPluginReceivedCount()
                                    assertEquals(BusinessInstanceState.Released, left.businessUi.stop(leftPeerReq).state)
                                    assertEquals(BusinessInstanceState.Released, right.businessUi.stop(rightPeerReq).state)

                                    val leftPeerReq2 = left.businessUi.prepare(PluginId.parse("sample.peer"), leftSession.binding.sessionId)
                                    val rightPeerReq2 = right.businessUi.prepare(PluginId.parse("sample.peer"), rightSession.binding.sessionId)
                                    coroutineScope {
                                        val s1 = async { left.businessUi.start(leftPeerReq2) }
                                        val s2 = async { right.businessUi.start(rightPeerReq2) }
                                        s1.await(); s2.await()
                                    }
                                    while (left.readPeerPluginReceivedCount() <= leftBefore || right.readPeerPluginReceivedCount() <= rightBefore) delay(15)

                                    assertEquals(BusinessInstanceState.Released, left.businessUi.stop(leftPeerReq2).state)
                                    assertEquals(BusinessInstanceState.Released, right.businessUi.stop(rightPeerReq2).state)
                                    assertEquals(0, left.trust.getSnapshot().activeSessions.single().activeChannelCount)

                                    assertTrue(left.connectionsUi.closeIdleSession(leftSession.binding.sessionId))
                                    while (right.connectionsUi.getSessions().isNotEmpty()) delay(15)
                                    assertTrue(left.trust.getSnapshot().activeSessions.isEmpty())
                                } finally {
                                    invitation.close()
                                    listening.cancelAndJoin()
                                }
                            }
                        } finally {
                            left.shutdown()
                            right.shutdown()
                        }
                    }
                }
            } finally {
                root.deleteRecursively()
            }
        }
    }

    @Test fun sharedPhysicalConnectionMultiplexesMultipleSessionsWithSlowPathIsolation() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        for (mode in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-shared-multisession-").toFile()
            try {
                val provider = TransportProviderId.parse("community.shared")
                val descriptor = TransportProviderDescriptor(provider, mode, 1200)
                val startNano = System.nanoTime()
                val nowUs = { (System.nanoTime() - startNano) / 1_000 + 1 }

                withTimeout(25_000) {
                    val mux = SharedPhysicalMultiplexer(descriptor, this)
                    mux.start()
                    try {
                        val leftAId = createTestIdentity(File(root, "leftA"))
                        val rightAId = createTestIdentity(File(root, "rightA"))
                        val leftBId = createTestIdentity(File(root, "leftB"))
                        val rightBId = createTestIdentity(File(root, "rightB"))

                        NextCoreStateStore.openBound(File(root, "leftA"), leftAId, HostIdentityCrypto::initialPeerId).use { leftAState ->
                            NextCoreStateStore.openBound(File(root, "rightA"), rightAId, HostIdentityCrypto::initialPeerId).use { rightAState ->
                                NextCoreStateStore.openBound(File(root, "leftB"), leftBId, HostIdentityCrypto::initialPeerId).use { leftBState ->
                                    NextCoreStateStore.openBound(File(root, "rightB"), rightBId, HostIdentityCrypto::initialPeerId).use { rightBState ->
                                        val pairA = establishSharedSessionPair(leftAState, leftAId, rightAState, rightAId, mux, slowDelayMs = 0, includeAudioSender = true, nowUs)
                                        val pairB = establishSharedSessionPair(leftBState, leftBId, rightBState, rightBId, mux, slowDelayMs = 8L, includeAudioSender = false, nowUs)
                                        try {
                                            assertEquals(1, mux.leftPhysicalReaders.get())
                                            assertEquals(1, mux.rightPhysicalReaders.get())
                                            assertEquals(0, mux.physicalCloses.get())
                                            assertNotEquals(pairA.leftSession.getSnapshot().binding.sessionId, pairB.leftSession.getSnapshot().binding.sessionId)

                                            mux.injectUnrelatedRecordOnRight()

                                            val compLeft = checkNotNull(pairA.leftSession.getCompanionSession())
                                            val compRight = checkNotNull(pairA.rightSession.getCompanionSession())
                                            val compEvents = Channel<ProtocolCompanionEvent>(Channel.UNLIMITED)
                                            val compReader = launch { compRight.receiveEvents().collect { compEvents.trySend(it) } }
                                            try {
                                                val req = ProtocolCompanionRequest(
                                                    compLeft.binding, UUID.randomUUID(), PluginId.parse("sample.peer"),
                                                    "https://github.com/community/sdk-samples",
                                                    listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.peer"), "^0.1.0", PluginId.parse("sample.peer"))))
                                                compLeft.sendRequest(req)
                                                assertEquals(req.requestId, (compEvents.receive() as ProtocolCompanionRequest).requestId)
                                            } finally {
                                                compReader.cancelAndJoin()
                                            }

                                            val aLeftBiz = pairA.leftHost.createBusiness(DuplexProbePlugin.declaration.id, BusinessScope.forPeer(pairA.rightPeer))
                                            val aRightBiz = pairA.rightHost.createBusiness(DuplexProbePlugin.declaration.id, BusinessScope.forPeer(pairA.leftPeer))
                                            val bindALeft = pairA.leftChannels.bind(pairA.leftDuplexInstance, BusinessInstanceRequest(aLeftBiz.snapshot.id, aLeftBiz.snapshot.scope, aLeftBiz.snapshot.generation), pairA.leftSession)
                                            val bindARight = pairA.rightChannels.bind(pairA.rightDuplexInstance, BusinessInstanceRequest(aRightBiz.snapshot.id, aRightBiz.snapshot.scope, aRightBiz.snapshot.generation), pairA.rightSession)

                                            val bLeftBiz = pairB.leftHost.createBusiness(DuplexProbePlugin.declaration.id, BusinessScope.forPeer(pairB.rightPeer))
                                            val bRightBiz = pairB.rightHost.createBusiness(DuplexProbePlugin.declaration.id, BusinessScope.forPeer(pairB.leftPeer))
                                            val bindBLeft = pairB.leftChannels.bind(pairB.leftDuplexInstance, BusinessInstanceRequest(bLeftBiz.snapshot.id, bLeftBiz.snapshot.scope, bLeftBiz.snapshot.generation), pairB.leftSession)
                                            val bindBRight = pairB.rightChannels.bind(pairB.rightDuplexInstance, BusinessInstanceRequest(bRightBiz.snapshot.id, bRightBiz.snapshot.scope, bRightBiz.snapshot.generation), pairB.rightSession)

                                            try {
                                                coroutineScope {
                                                    listOf(
                                                        async { aLeftBiz.start() },
                                                        async { aRightBiz.start() },
                                                        async { bLeftBiz.start() },
                                                        async { bRightBiz.start() },
                                                    ).awaitAll()
                                                }

                                                val aLeftLane = pairA.leftSample.lanes.getValue(aLeftBiz.snapshot.id)
                                                val aRightLane = pairA.rightSample.lanes.getValue(aRightBiz.snapshot.id)
                                                val bLeftLane = pairB.leftSample.lanes.getValue(bLeftBiz.snapshot.id)
                                                val bRightLane = pairB.rightSample.lanes.getValue(bRightBiz.snapshot.id)

                                                // Start real AudioSendingInstance on Session A alongside Duplex + Session B slow path!
                                                val audioRxScope = OwnedResourceScope()
                                                val audioRxLease = async {
                                                    val ch = pairA.rightSession.openChannel(
                                                        pairA.rightDuplexInstance,
                                                        BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(pairA.leftPeer), ExecutionGeneration.from(1)),
                                                        ChannelId.parse("audio/primary"),
                                                        CapabilityId.parse("business.audio.receive"),
                                                        ChannelFlowDirection.ReceiveOnly,
                                                        audioRxScope,
                                                    ) as IChannelMessageLease
                                                    ch.watchPeerProperties().first { p -> p.values.any { it.name == "audio.route" && it.value == "1" } }
                                                    ch.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route-ack", "1"))))
                                                    ch
                                                }

                                                val aAudioBiz = pairA.leftHost.createBusiness(AudioPlugin.declaration.id, BusinessScope.forPeer(pairA.rightPeer))
                                                val aAudioReq = BusinessInstanceRequest(aAudioBiz.snapshot.id, aAudioBiz.snapshot.scope, aAudioBiz.snapshot.generation)
                                                val bindAAudio = pairA.leftChannels.bind(pairA.leftAudioInstance!!, aAudioReq, pairA.leftSession)
                                                try {
                                                    aAudioBiz.start()
                                                    val rxAudio = audioRxLease.await()
                                                    val audioFrames = Channel<ChannelMessage>(Channel.UNLIMITED)
                                                    val audioReader = launch { rxAudio.receiveMessages().collect { audioFrames.trySend(it) } }
                                                    try {
                                                        val slowJob = async {
                                                            bLeftLane.send("session-b-slow-1".encodeToByteArray())
                                                            bRightLane.send("session-b-slow-ack".encodeToByteArray())
                                                            val gotB1 = bRightLane.receiveMessages().first()
                                                            val gotBAck = bLeftLane.receiveMessages().first()
                                                            assertArrayEquals("session-b-slow-1".encodeToByteArray(), gotB1.payload)
                                                            assertEquals(ChannelSequence.from(1uL, 64), gotB1.sequence)
                                                            assertArrayEquals("session-b-slow-ack".encodeToByteArray(), gotBAck.payload)
                                                            assertEquals(ChannelSequence.from(1uL, 64), gotBAck.sequence)
                                                        }

                                                        for (i in 1..8) {
                                                            val payload = "session-a-fast-$i".encodeToByteArray()
                                                            aLeftLane.send(payload)
                                                            val got = aRightLane.receiveMessages().first()
                                                            assertArrayEquals(payload, got.payload)
                                                            assertEquals(ChannelSequence.from(i.toULong(), 64), got.sequence)
                                                        }

                                                        pairA.pcmProvider!!.emitSineFrames(aAudioBiz.snapshot.id, 8)
                                                        val decoder = OpusDecoder(48_000, 1)
                                                        val pcmOut = ShortArray(960)
                                                        repeat(6) {
                                                            val pkt = audioFrames.receive()
                                                            assertTrue(decoder.decode(pkt.payload, 0, pkt.payload.size, pcmOut, 0, 960, false) > 0)
                                                        }
                                                        assertTrue(checkNotNull(pairA.audioSender!!.getMetrics(aAudioReq)).isSending)

                                                        slowJob.await()

                                                        // Close Session B; shared physical wire stays open and Session A continues!
                                                        bLeftBiz.stop()
                                                        bRightBiz.stop()
                                                        pairB.close()

                                                        assertEquals(0, mux.physicalCloses.get())
                                                        assertEquals(ProtocolSessionPhase.Authenticated, pairA.leftSession.getSnapshot().phase)
                                                        assertEquals(ProtocolSessionPhase.Authenticated, pairA.rightSession.getSnapshot().phase)

                                                        val postClose = "session-a-after-b-closed".encodeToByteArray()
                                                        aLeftLane.send(postClose)
                                                        val gotPost = aRightLane.receiveMessages().first()
                                                        assertArrayEquals(postClose, gotPost.payload)
                                                        assertEquals(ChannelSequence.from(9uL, 64), gotPost.sequence)
                                                    } finally {
                                                        aAudioBiz.stop()
                                                        rxAudio.release()
                                                        audioReader.cancelAndJoin()
                                                        audioRxScope.stop()
                                                    }
                                                } finally {
                                                    bindAAudio.close()
                                                }
                                            } finally {
                                                runCatching { aLeftBiz.stop() }
                                                runCatching { aRightBiz.stop() }
                                                bindALeft.close(); bindARight.close()
                                                bindBLeft.close(); bindBRight.close()
                                            }
                                        } finally {
                                            pairB.close()
                                            pairA.close()
                                        }
                                    }
                                }
                            }
                        }
                    } finally {
                        mux.close()
                    }
                }
            } finally {
                root.deleteRecursively()
            }
        }
    }

    private fun findRepoRoot(): File =
        generateSequence(File(requireNotNull(System.getProperty("user.dir"))).canonicalFile) { it.parentFile }
            .firstOrNull { File(it, "version.json").isFile }
            ?: File(requireNotNull(System.getenv("GIT_CONFIG_VALUE_0")))

    private fun parseSampleManifest(file: File): PluginManifest {
        val text = file.readText(Charsets.UTF_8)
        fun str(key: String): String = Regex("\"$key\"\\s*:\\s*\"([^\"]+)\"").find(text)!!.groupValues[1]
        val rolesBlock = Regex("\"roles\"\\s*:\\s*\\[([^]]*)]").find(text)!!.groupValues[1]
        val roles = Regex("\"([^\"]+)\"").findAll(rolesBlock).map {
            when (val r = it.groupValues[1]) {
                "business" -> PluginRole.Business
                "transport" -> PluginRole.Transport
                "core-service" -> PluginRole.CoreService
                "ui" -> PluginRole.Ui
                else -> error("Unknown role $r")
            }
        }.toList()
        val deployment = when (val d = str("deployment")) {
            "single-end" -> PluginDeployment.SingleEnd
            "coordinated" -> PluginDeployment.Coordinated
            else -> error("Unknown deployment $d")
        }
        val providedCaps = Regex("\"providedCapabilities\"\\s*:\\s*\\[([^]]*)]").find(text)?.let { m ->
            Regex("\"([^\"]+)\"").findAll(m.groupValues[1]).map { CapabilityId.parse(it.groupValues[1]) }.toList()
        } ?: emptyList()
        val providedServices = Regex("\"providedServices\"\\s*:\\s*\\[([^]]*)]").find(text)?.let { m ->
            Regex("\\{([^}]*)}").findAll(m.groupValues[1]).map { obj ->
                val body = obj.groupValues[1]
                val cap = Regex("\"capabilityId\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                val ver = Regex("\"contractVersion\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                ProvidedService(CapabilityId.parse(cap), ver)
            }.toList()
        } ?: emptyList()
        val serviceDeps = Regex("\"serviceDependencies\"\\s*:\\s*\\[([^]]*)]").find(text)?.let { m ->
            Regex("\\{([^}]*)}").findAll(m.groupValues[1]).map { obj ->
                val body = obj.groupValues[1]
                val cap = Regex("\"capabilityId\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                val range = Regex("\"contractRange\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                val opt = Regex("\"optional\"\\s*:\\s*(true|false)").find(body)?.groupValues?.get(1) == "true"
                ServiceDependency(CapabilityId.parse(cap), range, opt)
            }.toList()
        } ?: emptyList()
        val remoteReqs = Regex("\"remoteRequirements\"\\s*:\\s*\\[([^]]*)]").find(text)?.let { m ->
            Regex("\\{([^}]*)}").findAll(m.groupValues[1]).map { obj ->
                val body = obj.groupValues[1]
                val cap = Regex("\"capabilityId\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                val range = Regex("\"contractRange\"\\s*:\\s*\"([^\"]+)\"").find(body)!!.groupValues[1]
                val comp = Regex("\"companionPlugin\"\\s*:\\s*\"([^\"]+)\"").find(body)?.groupValues?.get(1)
                RemoteCapabilityRequirement(CapabilityId.parse(cap), range, comp?.let { PluginId.parse(it) })
            }.toList()
        } ?: emptyList()
        return PluginManifest(
            id = PluginId.parse(str("id")),
            publisher = str("publisher"),
            version = str("version"),
            apiRange = str("apiRange"),
            roles = roles,
            deployment = deployment,
            providedCapabilities = providedCaps,
            providedServices = providedServices,
            serviceDependencies = serviceDeps,
            remoteRequirements = remoteReqs,
        )
    }

    private fun createTestIdentity(dir: File): ProtectedLocalIdentity {
        dir.mkdirs()
        val keyGen = KeyGenerator.getInstance("AES").apply { init(256) }
        val secret = keyGen.generateKey()
        val protect: (ByteArray) -> ByteArray = { plain ->
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, secret)
            val iv = cipher.iv
            val enc = cipher.doFinal(plain)
            ByteArray(1 + iv.size + enc.size).also {
                it[0] = iv.size.toByte()
                iv.copyInto(it, 1)
                enc.copyInto(it, 1 + iv.size)
            }
        }
        val unprotect: (ByteArray) -> ByteArray = { blob ->
            val ivLen = blob[0].toInt() and 0xff
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, secret, GCMParameterSpec(128, blob, 1, ivLen))
            cipher.doFinal(blob, 1 + ivLen, blob.size - 1 - ivLen)
        }
        return ProtectedLocalIdentity(dir, protect, unprotect, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
    }

    private class TestAdmissionAuthority(
        private val store: NextCoreStateStore,
        private val identity: ProtectedLocalIdentity,
    ) : IProtocolAdmissionAuthority {
        override fun readPublicKey(): ByteArray = identity.readPublicKey()
        override fun sign(publicKey: ByteArray, exactMessage: ByteArray): ByteArray = identity.sign(publicKey, exactMessage)
        override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean =
            evaluate(use.verifiedPeer) != null && store.tryConsumeQrInvitation(
                QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, 1, use.expiresAtUnixSeconds), nowUnixSeconds)
        override fun evaluate(verifiedPeer: PeerId): Long? = store.getSnapshot().revision.coerceAtLeast(1)
        override fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))? {
            val pending = store.stageLongTermAdmission(StoredAdmission(
                evidence.instance, evidence.logicalSession, evidence.localPeer.value, evidence.verifiedPeer.value,
                evidence.identityAlgorithm, evidence.publicKey, evidence.bindingDigest, evidence.mechanismDigest,
                evidence.authorization, evidence.revision, evidence.deadline, evidence.permissionDigest, false))
            return { store.confirmLongTermAdmission(pending); { store.isCurrentConfirmedAdmission(pending) } }
        }
    }

    private inner class PublicConsumerNode(
        private val state: NextCoreStateStore,
        identity: ProtectedLocalIdentity,
        network: ConsumerNetwork,
        nowUs: () -> Long,
    ) {
        val localPeer = PeerId.parse(state.getSnapshot().localPeer)
        val peers = PeerDirectory()
        val protocol = ApprovedProtocolPlugin(localPeer, TestAdmissionAuthority(state, identity), nowUs)
        val sessionRegistry = SessionRegistry(localPeer)
        val connectionPool = ConnectionLeasePool(sessionRegistry)
        lateinit var host: PluginRuntimeHost
        val transports = TransportRuntime { host.isCurrentPlugin(it) }
        val sessions: SessionDirectoryPlugin = SessionDirectoryPlugin(
            sessionRegistry, connectionPool, protocol,
            { host.snapshots.single { it.id == ApprovedProtocolPlugin.declaration.id }.instanceId },
            sessionAuthenticated = { session, scope -> session.publishLocalCapabilities({ host.getPublishedCapabilities() }, scope) },
        )
        val dispatcher = ConfirmedConnectionDispatcher(peers, transports, connectionPool, sessions, protocol,
            confirmInvitation = peers::confirmInvitationTarget) { host.isCurrentPlugin(it) }
        val channels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, { owner, purpose, snap ->
            val entry = host.snapshots.singleOrNull { it.instanceId == owner && it.state == PluginRuntimeState.Initialized }
            val manifest = entry?.let { e -> host.declarations.singleOrNull { it.id == e.id } }
            manifest != null && manifest.providedCapabilities.contains(purpose) &&
                manifest.remoteRequirements.filterNotNull().all { req ->
                    snap.peerCapabilities.count { c -> c.capabilityId == req.capabilityId && PluginVersionRange.matches(req.contractRange, c.contractVersion) } == 1
                }
        })
        val businessUi = PublicBusinessInstancesBridge({ host }, sessions, channels)
        val connectionsUi = PublicPeerConnectionsBridge(peers, transports, sessions, dispatcher, localPeer)
        val transport = ConsumerTransport(network, localPeer)
        val trust = TrustDomainService(state, sessions::getProtocolSessions, sessionRegistry::getSnapshot, peers::getSnapshot)
        private var peerPluginInstance: Any? = null

        init {
            host = PluginRuntimeHost(listOf(
                HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
                HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(peers) }),
                HostPluginDefinition(TransportRuntime.declaration, { transports }),
                HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
                HostPluginDefinition(TrustCorePlugin.declaration, { TrustCorePlugin(trust) }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { dispatcher }),
                HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { channels }),
                HostPluginDefinition(PublicBusinessInstancesBridge.declaration, { businessUi }),
                HostPluginDefinition(PublicPeerConnectionsBridge.declaration, { connectionsUi }),
                HostPluginDefinition(transport.declaration, { transport }, attachNative = { p, res -> transports.attach(transport.declaration, p, res) }),
            ))
        }

        suspend fun initialize() {
            host.initialize()
            val samplesDir = File(findRepoRoot(), "examples/plugins/android")
            val items = listOf<Pair<String, () -> IPlugin>>(
                "provider.json" to { community.sample.ProviderPlugin() },
                "local.json" to { community.sample.LocalPlugin() },
                "peer.json" to { community.sample.PeerPlugin().also { peerPluginInstance = it } },
            )
            for ((fileName, create) in items) {
                val manifest = parseSampleManifest(File(samplesDir, fileName))
                assertTrue(PluginVersionCompatibility.check(manifest, host.declarations, PluginApiMetadata.version).isEmpty())
                host.registerExternal(HostPluginDefinition(manifest, create))
                host.activateExternal(manifest.id)
            }
        }

        fun readPeerPluginReceivedCount(): Int =
            runCatching { peerPluginInstance?.javaClass?.getMethod("getReceivedMessages")?.invoke(peerPluginInstance) as? Int }.getOrNull() ?: 0

        fun readPeerPluginState(): String? =
            runCatching { peerPluginInstance?.javaClass?.getMethod("getVerifiedPeerState")?.invoke(peerPluginInstance) as? String }.getOrNull()

        suspend fun shutdown() = host.shutdown()
    }

    private class PublicBusinessInstancesBridge(
        private val host: () -> PluginRuntimeHost,
        private val sessions: SessionDirectoryPlugin,
        private val channels: BusinessChannelServicesPlugin,
    ) : IPlugin, IBusinessInstanceCommands {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.business-instances"), "modi.core", "0.1.0", "^0.1.23",
                roles = listOf(PluginRole.CoreService),
                packageDependencies = listOf(PackageDependency(SessionDirectoryPlugin.declaration.id, "*"), PackageDependency(BusinessChannelServicesPlugin.declaration.id, "*")),
            )
        }
        private class Entry(val controller: BusinessInstanceController, val child: IChildResourceScope)
        private val entries = ConcurrentHashMap<BusinessInstanceId, Entry>()
        private val history = ConcurrentHashMap<BusinessInstanceId, BusinessInstanceSnapshot>()
        private lateinit var resources: IResourceScope

        override suspend fun initialize(context: IPluginContext) { resources = context.resources }
        override suspend fun release() { entries.keys.toList().forEach { id -> entries[id]?.let { stopEntry(id, it) } } }
        override fun getSnapshots(): List<BusinessInstanceSnapshot> = entries.values.map { it.controller.snapshot } + history.values

        override suspend fun prepare(pluginId: PluginId, sessionId: SessionId?): BusinessInstanceRequest {
            val root = host()
            val identity = root.snapshots.singleOrNull { it.id == pluginId && it.state == PluginRuntimeState.Initialized }
                ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
            val decl = root.declarations.single { it.id == pluginId }
            val session = sessionId?.let { sessions.findAuthenticatedSession(it) ?: throw ServiceAccessException(PluginFailureCode.Unauthorized) }
            if (session != null && decl.remoteRequirements.filterNotNull().any { req ->
                    session.getSnapshot().peerCapabilities.count { c -> c.capabilityId == req.capabilityId && PluginVersionRange.matches(req.contractRange, c.contractVersion) } != 1
                }) throw ServiceAccessException(PluginFailureCode.DependencyMissing)
            val child = resources.createChild()
            val controller = root.createBusiness(pluginId, session?.let { BusinessScope.forPeer(it.getSnapshot().binding.expectedPeer) } ?: BusinessScope.Local)
            val req = BusinessInstanceRequest(controller.snapshot.id, controller.snapshot.scope, controller.snapshot.generation)
            if (session != null) {
                val bind = channels.bind(identity.instanceId, req, session)
                child.resources.defer { bind.close() }
            }
            child.resources.defer { controller.release() }
            entries[req.id] = Entry(controller, child)
            return req
        }

        override suspend fun start(request: BusinessInstanceRequest): BusinessInstanceSnapshot {
            val entry = entries[request.id] ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
            entry.controller.start()
            return entry.controller.snapshot
        }

        override suspend fun stop(request: BusinessInstanceRequest): BusinessInstanceSnapshot {
            val entry = entries.remove(request.id) ?: return history[request.id] ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
            return stopEntry(request.id, entry)
        }

        private suspend fun stopEntry(id: BusinessInstanceId, entry: Entry): BusinessInstanceSnapshot {
            entry.controller.release()
            entry.child.release()
            val snap = entry.controller.snapshot
            history[id] = snap
            return snap
        }
    }

    private class IsolationUiProbePlugin : IPlugin, IPeerSnapshotObserver, ISessionSnapshotObserver, ITrustSnapshotObserver {
        private var peerUpdates: IServiceLease<IPeerUpdates>? = null
        private var sessionUpdates: IServiceLease<ISessionUpdates>? = null
        private var trustDirectory: IServiceLease<ITrustDomainDirectory>? = null
        private var trustUpdates: IServiceLease<ITrustUpdates>? = null
        val trustUpdatesProxy: ITrustUpdates? get() = trustUpdates?.service
        @Volatile var cachedUiSelectedBoolean: Boolean = false
        val observedTrustSnapshots = AtomicInteger(0)

        override suspend fun initialize(context: IPluginContext) {
            peerUpdates = context.services.acquire(CapabilityId.parse("peer.updates"), IPeerUpdates::class.java)
            sessionUpdates = context.services.acquire(CapabilityId.parse("session.updates"), ISessionUpdates::class.java)
            trustDirectory = context.services.acquire(CapabilityId.parse("trust.directory"), ITrustDomainDirectory::class.java)
            trustUpdates = context.services.acquire(CapabilityId.parse("trust.updates"), ITrustUpdates::class.java)
            peerUpdates!!.service.subscribe(this)
            sessionUpdates!!.service.subscribe(this)
            trustUpdates!!.service.subscribe(this)
        }

        override fun onSnapshot(snapshot: PeerDirectorySnapshot) = Unit
        override fun onSnapshot(snapshot: SessionDirectorySnapshot) = Unit
        override fun onSnapshot(snapshot: TrustDomainViewSnapshot) { observedTrustSnapshots.incrementAndGet() }

        override suspend fun release() {
            trustUpdates?.release()
            trustDirectory?.release()
            sessionUpdates?.release()
            peerUpdates?.release()
        }
    }

    private class ThrowingBusinessPlugin : IPlugin, IBusinessPlugin {
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            @Volatile private var current = BusinessInstanceSnapshot(
                context.request.id,
                context.request.scope,
                context.request.generation,
                BusinessInstanceState.Created,
            )
            override val snapshot: BusinessInstanceSnapshot get() = current
            override suspend fun start() {
                current = current.copy(
                    state = BusinessInstanceState.StartFailed,
                    failure = PluginFailure(PluginFailureCode.InternalFailure, "Simulated dependent business start failure."),
                )
                throw IllegalStateException("Simulated dependent business start failure.")
            }
            override suspend fun stop() = Unit
        }
    }

    private class PublicPeerConnectionsBridge(
        private val peers: PeerDirectory,
        private val transports: TransportRuntime,
        private val sessions: SessionDirectoryPlugin,
        private val dispatcher: ConfirmedConnectionDispatcher,
        private val localPeer: PeerId,
    ) : IPlugin, IPeerConnectionCommands {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.client-connections"), "modi.core", "0.1.0", "^0.1.26",
                roles = listOf(PluginRole.CoreService),
                packageDependencies = listOf(PackageDependency(ConfirmedConnectionDispatcher.declaration.id, "*"), PackageDependency(PeerDirectoryPlugin.declaration.id, "*")),
            )
        }
        private var caller: PluginInstanceId? = null
        private fun callerId(): PluginInstanceId = checkNotNull(caller)
        override suspend fun initialize(context: IPluginContext) { caller = context.instanceId }
        override suspend fun release() = Unit
        override fun getPeers(): PeerDirectorySnapshot = peers.getSnapshot()
        override fun getProviders(): List<TransportProviderDescriptor> = transports.getProviders()
        override fun getSessions(): List<ProtocolSessionSnapshot> = sessions.getProtocolSessions()
        override suspend fun closeIdleSession(session: SessionId): Boolean = sessions.closeIdleSession(session)
        override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget = dispatcher.readInvitation(callerId(), presentation)
        override suspend fun connectObservation(observation: UUID): ProtocolSessionSnapshot {
            val conf = peers.confirmTarget(callerId(), observation)
            return try { dispatcher.connect(callerId(), conf).getSnapshot() } finally { peers.clearTarget(callerId(), conf) }
        }
        override suspend fun connectInvitation(presentation: String, selected: ProtocolInvitationEndpoint): ProtocolSessionSnapshot {
            val conf = dispatcher.confirmInvitation(callerId(), presentation, selected)
            return try { dispatcher.connectInvitation(callerId(), conf, presentation).getSnapshot() } finally { peers.clearTarget(callerId(), conf) }
        }
        override suspend fun createInvitation(providers: List<TransportProviderId>): IPeerInvitationLease {
            val issued = dispatcher.prepareInvitation(callerId(), localPeer, providers)
            return object : IPeerInvitationLease {
                override val document: ProtocolInvitationDocument get() = issued.document
                override suspend fun close() = issued.release()
            }
        }
        override suspend fun listen(provider: TransportProviderId) = dispatcher.listen(callerId(), provider) { }
        override suspend fun forgetPeer(peer: PeerId) { peers.revokePeer(peer) }
    }

    private class ConsumerNetwork(provider: TransportProviderId, mode: TransportDeliveryMode) {
        val descriptor = TransportProviderDescriptor(provider, mode, 1200)
        val pending = Channel<ConsumerPipeConnection>(Channel.UNLIMITED)
    }

    private class ConsumerTransport(private val network: ConsumerNetwork, owner: PeerId)
        : IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportPreparation {
        private val listening = CompletableDeferred<Unit>()
        val declaration = PluginManifest(
            PluginId.parse("transport.consumer.${owner.value.take(8)}"), "community.test", "0.1.0", "*",
            roles = listOf(PluginRole.Transport),
        )
        override val descriptor: TransportProviderDescriptor get() = network.descriptor
        suspend fun awaitListening() = listening.await()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> = listOf(TransportEndpoint.parse("fixture:sdk-consumer"))
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
            val aToB = Channel<ByteArray>(Channel.UNLIMITED)
            val bToA = Channel<ByteArray>(Channel.UNLIMITED)
            val client = ConsumerPipeConnection(descriptor, aToB, bToA)
            val server = ConsumerPipeConnection(descriptor, bToA, aToB)
            network.pending.send(server)
            return client
        }
        override fun accept(): Flow<ITransportConnection> = flow {
            listening.complete(Unit)
            for (conn in network.pending) emit(conn)
        }
    }

    private class ConsumerPipeConnection(
        override val descriptor: TransportProviderDescriptor,
        private val outbound: Channel<ByteArray>,
        private val inbound: Channel<ByteArray>,
    ) : ITransportConnection {
        override val id: ConnectionId = ConnectionId.new()
        @Volatile private var currentState = TransportConnectionState.Connected
        override val state: TransportConnectionState get() = currentState
        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            if (currentState != TransportConnectionState.Connected) throw IOException("Closed")
            val copy = payload.copyOf()
            if (descriptor.deliveryMode == TransportDeliveryMode.ByteStream && copy.size > 11) {
                outbound.send(copy.copyOfRange(0, 11))
                outbound.send(copy.copyOfRange(11, copy.size))
            } else outbound.send(copy)
            return TransportSendReceipt(copy.size)
        }
        override fun receive(): Flow<ByteArray> = flow { for (item in inbound) emit(item) }
        override suspend fun close() {
            currentState = TransportConnectionState.Closed
            outbound.close(); inbound.close()
        }
    }

    private class SharedPhysicalMultiplexer(
        val descriptor: TransportProviderDescriptor,
        private val parentScope: CoroutineScope,
    ) {
        private val leftToRightWire = Channel<ByteArray>(Channel.UNLIMITED)
        private val rightToLeftWire = Channel<ByteArray>(Channel.UNLIMITED)
        private val leftWriteMutex = Mutex()
        private val rightWriteMutex = Mutex()
        private val routeLock = Any()
        private val leftRoutes = ProtocolRecordRoutes<VirtualMuxConnection>(16)
        private val rightRoutes = ProtocolRecordRoutes<VirtualMuxConnection>(16)
        private val leftEarly = HashMap<String, MutableList<ByteArray>>()
        private val rightEarly = HashMap<String, MutableList<ByteArray>>()
        private val rightIncoming = Channel<VirtualMuxConnection>(Channel.UNLIMITED)
        private var leftJob: Job? = null
        private var rightJob: Job? = null
        val leftPhysicalReaders = AtomicInteger(0)
        val rightPhysicalReaders = AtomicInteger(0)
        val physicalCloses = AtomicInteger(0)

        fun start() {
            leftJob = parentScope.launch { pumpPhysicalSide(rightToLeftWire, leftRoutes, leftEarly, acceptIncoming = false) { leftPhysicalReaders.incrementAndGet() } }
            rightJob = parentScope.launch { pumpPhysicalSide(leftToRightWire, rightRoutes, rightEarly, acceptIncoming = true) { rightPhysicalReaders.incrementAndGet() } }
        }

        fun openClientVirtualConnection(slowDelayMs: Long): VirtualMuxConnection = VirtualMuxConnection(this, parentScope, isLeft = true, slowDelayMs)
        suspend fun acceptServerVirtualConnection(): VirtualMuxConnection = rightIncoming.receive()

        suspend fun injectUnrelatedRecordOnRight() {
            val hex = System.getProperty("modi.protocol.candidate.framingRecordHex") ?: return
            val bytes = hex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
            bytes[8] = (bytes[8].toInt() xor 0x5a).toByte()
            leftWriteMutex.withLock { leftToRightWire.send(bytes) }
        }

        private suspend fun pumpPhysicalSide(
            inboundWire: Channel<ByteArray>,
            routes: ProtocolRecordRoutes<VirtualMuxConnection>,
            earlyBuffer: HashMap<String, MutableList<ByteArray>>,
            acceptIncoming: Boolean,
            onStarted: () -> Unit,
        ) {
            onStarted()
            val reader = ProtocolRecordReader(descriptor.deliveryMode, minOf(65_575, descriptor.maximumSendBytes)) { bytes, count, stream ->
                val slice = if (count == bytes.size) bytes else bytes.copyOf(count)
                val hint = ProtocolSession.inspectRecord(slice, stream)
                ProtocolRecordHint(
                    when (hint.status) {
                        ProtocolSession.OK -> ProtocolRecordStatus.Complete
                        ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
                        else -> ProtocolRecordStatus.Invalid
                    },
                    hint.bytes.toInt(),
                )
            }
            reader.read(flow { for (chunk in inboundWire) emit(chunk) }).collect { record ->
                val hint = ProtocolSession.inspectRecord(record, false)
                if (hint.status != 0) return@collect
                val alias = hint.contextAlias()
                var newServer: VirtualMuxConnection? = null
                synchronized(routeLock) {
                    var target = routes.find(alias)
                    if (target == null && acceptIncoming) {
                        val offer = runCatching { ProtocolSession.inspectIncomingOffer(record) }.getOrNull()
                        if (offer != null && offer.status == 0) {
                            target = VirtualMuxConnection(this, parentScope, isLeft = false, slowDelayMs = 0)
                            newServer = target
                            target.trackRoute(routes.register(alias, target))
                        }
                    }
                    if (target != null) {
                        target.tryDeliver(record)
                    } else if (earlyBuffer.size < 16) {
                        val key = alias.joinToString("") { "%02x".format(it) }
                        val list = earlyBuffer.getOrPut(key) { mutableListOf() }
                        if (list.size < 16) list.add(record)
                    }
                }
                if (newServer != null) rightIncoming.send(newServer!!)
            }
        }

        fun registerOutboundRouteIfNeeded(sender: VirtualMuxConnection, isLeft: Boolean, bytes: ByteArray) {
            val hint = runCatching { ProtocolSession.inspectRecord(bytes, false) }.getOrNull() ?: return
            if (hint.status != 0) return
            val alias = hint.contextAlias()
            synchronized(routeLock) {
                val routes = if (isLeft) leftRoutes else rightRoutes
                val early = if (isLeft) leftEarly else rightEarly
                if (routes.find(alias) == null) {
                    sender.trackRoute(routes.register(alias, sender))
                    val key = alias.joinToString("") { "%02x".format(it) }
                    early.remove(key)?.forEach { sender.tryDeliver(it) }
                }
            }
        }

        suspend fun writeToPhysicalWire(isLeft: Boolean, bytes: ByteArray) {
            val mutex = if (isLeft) leftWriteMutex else rightWriteMutex
            val wire = if (isLeft) leftToRightWire else rightToLeftWire
            mutex.withLock {
                if (descriptor.deliveryMode == TransportDeliveryMode.ByteStream && bytes.size > 13) {
                    wire.send(bytes.copyOfRange(0, 13))
                    wire.send(bytes.copyOfRange(13, bytes.size))
                } else wire.send(bytes)
            }
        }

        fun unregisterRoutes(conn: VirtualMuxConnection, isLeft: Boolean) {
            synchronized(routeLock) {
                val routes = if (isLeft) leftRoutes else rightRoutes
                conn.takeRoutes().forEach { routes.remove(it) }
            }
        }

        suspend fun close() {
            physicalCloses.incrementAndGet()
            leftToRightWire.close(); rightToLeftWire.close()
            leftJob?.cancelAndJoin(); rightJob?.cancelAndJoin()
        }
    }

    private class VirtualMuxConnection(
        private val mux: SharedPhysicalMultiplexer,
        @Suppress("UNUSED_PARAMETER") scope: CoroutineScope,
        private val isLeft: Boolean,
        private val slowDelayMs: Long,
    ) : ITransportConnection {
        private val inbound = Channel<ByteArray>(Channel.UNLIMITED)
        private val routes = mutableListOf<ProtocolRecordRoutes.Route<VirtualMuxConnection>>()
        @Volatile private var currentState = TransportConnectionState.Connected
        override val id: ConnectionId = ConnectionId.new()
        override val descriptor: TransportProviderDescriptor get() = mux.descriptor
        override val state: TransportConnectionState get() = currentState

        fun trackRoute(route: ProtocolRecordRoutes.Route<VirtualMuxConnection>) = synchronized(routes) { routes.add(route) }
        fun takeRoutes(): List<ProtocolRecordRoutes.Route<VirtualMuxConnection>> = synchronized(routes) { routes.toList().also { routes.clear() } }
        fun tryDeliver(record: ByteArray) { if (currentState == TransportConnectionState.Connected) inbound.trySend(record) }
        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            if (currentState != TransportConnectionState.Connected) throw IOException("Virtual mux closed")
            val copy = payload.copyOf()
            mux.registerOutboundRouteIfNeeded(this, isLeft, copy)
            if (slowDelayMs > 0) delay(slowDelayMs)
            mux.writeToPhysicalWire(isLeft, copy)
            return TransportSendReceipt(copy.size)
        }
        override fun receive(): Flow<ByteArray> = flow { for (item in inbound) emit(item) }
        override suspend fun close() {
            currentState = TransportConnectionState.Closed
            mux.unregisterRoutes(this, isLeft)
            inbound.close()
        }
    }

    private class SharedSessionPair(
        val leftPeer: PeerId,
        val rightPeer: PeerId,
        val leftHost: PluginRuntimeHost,
        val rightHost: PluginRuntimeHost,
        val leftChannels: BusinessChannelServicesPlugin,
        val rightChannels: BusinessChannelServicesPlugin,
        val leftSample: DuplexProbePlugin,
        val rightSample: DuplexProbePlugin,
        val leftDuplexInstance: PluginInstanceId,
        val rightDuplexInstance: PluginInstanceId,
        val leftAudioInstance: PluginInstanceId?,
        val audioSender: AudioPlugin?,
        val pcmProvider: SyntheticPcmPlugin?,
        val leftSession: ProtocolSessionOwner,
        val rightSession: ProtocolSessionOwner,
        private val sessionScope: OwnedResourceScope,
        private val capScope: OwnedResourceScope,
        private val qrScope: OwnedResourceScope,
    ) {
        private var closed = false
        suspend fun close() {
            if (closed) return
            closed = true
            capScope.stop(); qrScope.stop()
            coroutineScope {
                val c1 = async { leftSession.close() }
                val c2 = async { rightSession.close() }
                c1.await(); c2.await()
            }
            sessionScope.stop()
            leftHost.shutdown(); rightHost.shutdown()
        }
    }

    private suspend fun establishSharedSessionPair(
        leftState: NextCoreStateStore, leftId: ProtectedLocalIdentity,
        rightState: NextCoreStateStore, rightId: ProtectedLocalIdentity,
        mux: SharedPhysicalMultiplexer, slowDelayMs: Long, includeAudioSender: Boolean,
        nowUs: () -> Long,
    ): SharedSessionPair = coroutineScope {
        val leftPeer = PeerId.parse(leftState.getSnapshot().localPeer)
        val rightPeer = PeerId.parse(rightState.getSnapshot().localPeer)
        val qrScope = OwnedResourceScope()
        val sessionScope = OwnedResourceScope()
        val capScope = OwnedResourceScope()
        val leftProto = ApprovedProtocolPlugin(leftPeer, TestAdmissionAuthority(leftState, leftId), nowUs)
        val rightProto = ApprovedProtocolPlugin(rightPeer, TestAdmissionAuthority(rightState, rightId), nowUs)

        val leftReg = SessionRegistry(leftPeer)
        val rightReg = SessionRegistry(rightPeer)
        val leftPool = ConnectionLeasePool(leftReg)
        val rightPool = ConnectionLeasePool(rightReg)
        lateinit var leftHost: PluginRuntimeHost
        lateinit var rightHost: PluginRuntimeHost
        val leftSessions = SessionDirectoryPlugin(leftReg, leftPool, leftProto, { leftHost.snapshots.single { it.id == ApprovedProtocolPlugin.declaration.id }.instanceId })
        val rightSessions = SessionDirectoryPlugin(rightReg, rightPool, rightProto, { rightHost.snapshots.single { it.id == ApprovedProtocolPlugin.declaration.id }.instanceId })
        val leftChannels = BusinessChannelServicesPlugin({ leftHost.isCurrentPlugin(it) }, { _, _, s -> s.phase == ProtocolSessionPhase.Authenticated })
        val rightChannels = BusinessChannelServicesPlugin({ rightHost.isCurrentPlugin(it) }, { _, _, s -> s.phase == ProtocolSessionPhase.Authenticated })
        val leftSample = DuplexProbePlugin()
        val rightSample = DuplexProbePlugin()
        val audioSender = if (includeAudioSender) AudioPlugin() else null
        val pcmProvider = if (includeAudioSender) SyntheticPcmPlugin() else null

        val leftDefs = mutableListOf(
            HostPluginDefinition(ApprovedProtocolPlugin.declaration, { leftProto }),
            HostPluginDefinition(SessionDirectoryPlugin.declaration, { leftSessions }),
            HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { leftChannels }),
            HostPluginDefinition(DuplexProbePlugin.declaration, { leftSample }),
        )
        if (includeAudioSender) {
            leftDefs.add(HostPluginDefinition(SyntheticPcmPlugin.declaration, { pcmProvider!! }))
            leftDefs.add(HostPluginDefinition(AudioPlugin.declaration, { audioSender!! }))
        }
        leftHost = PluginRuntimeHost(leftDefs)
        rightHost = PluginRuntimeHost(listOf(
            HostPluginDefinition(ApprovedProtocolPlugin.declaration, { rightProto }),
            HostPluginDefinition(SessionDirectoryPlugin.declaration, { rightSessions }),
            HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { rightChannels }),
            HostPluginDefinition(DuplexProbePlugin.declaration, { rightSample }),
        ))
        leftHost.initialize(); rightHost.initialize()

        val invitation = rightProto.createInvitation(rightPeer, listOf(ProtocolInvitationEndpoint(mux.descriptor.id, TransportEndpoint.parse("fixture:shared"))), java.time.Instant.now().plusSeconds(120), qrScope)
        val clientWire = mux.openClientVirtualConnection(slowDelayMs)
        val acceptingServer = async { mux.acceptServerVirtualConnection() }

        val leftAdmBinding = ProtocolAdmissionBinding(leftPeer, rightPeer, clientWire.id, ExecutionGeneration.from(1), false)
        val leftAdmUsage = MuxAdmissionUsage(clientWire, leftAdmBinding, invitation.presentation)
        val admittingLeft = async { leftProto.admit(leftAdmBinding, leftAdmUsage) }

        val serverWire = acceptingServer.await()
        val rightAdmBinding = ProtocolAdmissionBinding(rightPeer, null, serverWire.id, ExecutionGeneration.from(1), true)
        val rightAdmUsage = MuxAdmissionUsage(serverWire, rightAdmBinding, null)
        val admittingRight = async { rightProto.admit(rightAdmBinding, rightAdmUsage) }

        val leftLease = admittingLeft.await()
        val rightLease = admittingRight.await()
        leftAdmUsage.deactivate(); rightAdmUsage.deactivate()

        val leftOwnerId = leftHost.snapshots.single { s -> s.id == ApprovedProtocolPlugin.declaration.id }.instanceId
        val rightOwnerId = rightHost.snapshots.single { s -> s.id == ApprovedProtocolPlugin.declaration.id }.instanceId
        val leftSession = ProtocolSessionOwner.open(leftReg, leftPool.register(rightPeer, clientWire), rightPeer,
            leftOwnerId, leftOwnerId, leftProto, sessionScope, { }, leftLease::bindSession)
        val rightSession = ProtocolSessionOwner.open(rightReg, rightPool.register(leftPeer, serverWire), leftPeer,
            rightOwnerId, rightOwnerId, rightProto, sessionScope, { }, rightLease::bindSession)
        leftLease.close(); rightLease.close()

        leftSession.publishLocalCapabilities({
            if (includeAudioSender) listOf(ProvidedService(CapabilityId.parse("business.audio.send"), "0.1.0"), ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"))
            else listOf(ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"))
        }, capScope)
        rightSession.publishLocalCapabilities({
            if (includeAudioSender) listOf(ProvidedService(CapabilityId.parse("business.audio.receive"), "0.1.0"), ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"))
            else listOf(ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0"))
        }, capScope)

        while (
            leftSession.getSnapshot().peerCapabilities.none { c -> c.capabilityId.value == "sample.peer" } ||
            rightSession.getSnapshot().peerCapabilities.none { c -> c.capabilityId.value == "sample.peer" } ||
            leftSession.getSnapshot().peerCapabilities.none { c -> c.capabilityId.value == "plugin.install-coordination" }
        ) delay(15)

        SharedSessionPair(
            leftPeer, rightPeer, leftHost, rightHost, leftChannels, rightChannels, leftSample, rightSample,
            leftHost.snapshots.single { s -> s.id == DuplexProbePlugin.declaration.id }.instanceId,
            rightHost.snapshots.single { s -> s.id == DuplexProbePlugin.declaration.id }.instanceId,
            if (includeAudioSender) leftHost.snapshots.single { s -> s.id == AudioPlugin.declaration.id }.instanceId else null,
            audioSender, pcmProvider, leftSession, rightSession, sessionScope, capScope, qrScope,
        )
    }

    private class MuxAdmissionUsage(
        private val wire: VirtualMuxConnection,
        override val binding: ProtocolAdmissionBinding,
        private val presentation: String?,
    ) : IProtocolAdmissionUsage, IProtocolInvitationAdmissionUsage {
        @Volatile private var active = true
        override val descriptor: TransportProviderDescriptor get() = wire.descriptor
        override val isActive: Boolean get() = active && wire.state == TransportConnectionState.Connected
        override fun getInvitationPresentation(): String? = if (active) presentation else null
        fun deactivate() { active = false }
        override suspend fun send(payload: ByteArray): TransportSendReceipt = wire.send(payload)
        override fun receive(): Flow<ByteArray> = wire.receive()
    }

    private class DuplexProbePlugin : IPlugin, IBusinessPlugin {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.duplex.probe"), "community.test", "0.1.0", "*",
                roles = listOf(PluginRole.Business),
                providedCapabilities = listOf(CapabilityId.parse("sample.peer")),
                serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")),
            )
        }
        val lanes = ConcurrentHashMap<BusinessInstanceId, IChannelMessageLease>()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            private var factory: IServiceLease<IChannelFactory>? = null
            private var lane: IChannelMessageLease? = null
            override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope, context.request.generation, BusinessInstanceState.Created)
                private set
            override suspend fun start() {
                val f = context.services.acquire(BusinessChannelServicesPlugin.factoryCapability, IChannelFactory::class.java)
                factory = f
                val l = f.service.openMessages(ChannelId.parse("sample/primary"), CapabilityId.parse("sample.peer"), ChannelFlowDirection.Duplex)
                lane = l
                lanes[context.request.id] = l
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            }
            override suspend fun stop() {
                lanes.remove(context.request.id)
                lane?.release(); factory?.release()
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class SyntheticPcmPlugin : IPlugin, IServicePlugin {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.pcm.source"), "community.test", "0.1.0", "*",
                roles = listOf(PluginRole.CoreService),
                providedServices = listOf(ProvidedService(AudioPlugin.pcmSource, "0.1.0")),
            )
        }
        class Source : IAudioPcmSource {
            val pcm = Channel<ByteArray>(Channel.UNLIMITED)
            override val route: Int = 1
            override suspend fun awaitReady() = Unit
            override fun frames(): Flow<ByteArray> = pcm.receiveAsFlow()
        }
        private val sources = ConcurrentHashMap<BusinessInstanceId, Source>()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() { sources.values.forEach { it.pcm.close() } }
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(AudioPlugin.pcmSource, IAudioPcmSource::class.java) { binding ->
                Source().also { sources[checkNotNull(binding.business).id] = it }
            }
        }
        suspend fun emitSineFrames(id: BusinessInstanceId, count: Int) {
            var source = sources[id]
            while (source == null) { delay(10); source = sources[id] }
            var phase = 0.0
            val step = 2.0 * PI * 440.0 / 48_000.0
            repeat(count) {
                val buf = java.nio.ByteBuffer.allocate(1920).order(java.nio.ByteOrder.LITTLE_ENDIAN)
                repeat(960) { buf.putShort((sin(phase) * 12_000.0).toInt().toShort()); phase += step }
                source.pcm.send(buf.array())
                delay(12)
            }
        }
    }
}
