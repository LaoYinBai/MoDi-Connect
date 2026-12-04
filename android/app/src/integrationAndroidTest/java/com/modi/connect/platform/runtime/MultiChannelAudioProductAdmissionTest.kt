package com.modi.connect.platform.runtime

import android.content.Context
import android.net.wifi.WifiManager
import android.os.PowerManager
import android.os.SystemClock
import android.util.Log
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.BuildConfig
import com.modi.connect.audio.platform.AndroidAudioServicesPlugin
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.ChannelProperty
import com.modi.connect.core.channels.ChannelSequence
import com.modi.connect.core.channels.IChannelFactory
import com.modi.connect.core.channels.IChannelMessageLease
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.peers.PeerTrustState
import com.modi.connect.core.plugins.BusinessInstanceId
import com.modi.connect.core.plugins.BusinessInstanceRequest
import com.modi.connect.core.plugins.BusinessInstanceSnapshot
import com.modi.connect.core.plugins.BusinessInstanceState
import com.modi.connect.core.plugins.BusinessScope
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.IBusinessCapability
import com.modi.connect.core.plugins.IBusinessContext
import com.modi.connect.core.plugins.IBusinessInstance
import com.modi.connect.core.plugins.IBusinessPlugin
import com.modi.connect.core.plugins.IPlugin
import com.modi.connect.core.plugins.IPluginContext
import com.modi.connect.core.plugins.IServiceLease
import com.modi.connect.core.plugins.IServicePlugin
import com.modi.connect.core.plugins.IServicePublisher
import com.modi.connect.core.plugins.PackageDependency
import com.modi.connect.core.plugins.PluginCompanionPhase
import com.modi.connect.core.plugins.PluginDeployment
import com.modi.connect.core.plugins.PluginId
import com.modi.connect.core.plugins.PluginImportResult
import com.modi.connect.core.plugins.PluginManifest
import com.modi.connect.core.plugins.PluginRole
import com.modi.connect.core.plugins.ProvidedService
import com.modi.connect.core.plugins.RemoteCapabilityRequirement
import com.modi.connect.core.plugins.ServiceDependency
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolCompanionRequest
import com.modi.connect.core.protocols.ProtocolInvitationEndpoint
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.core.protocols.ProtocolSessionSnapshot
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.peers.PeerDirectoryPlugin
import com.modi.connect.state.StatePeerMemoryStore
import com.modi.connect.platform.storage.AndroidIdentityProtection
import com.modi.connect.pluginhosting.PluginCompanionCoordinator
import com.modi.connect.pluginhosting.PluginCompanionExchange
import com.modi.connect.plugins.audio.AudioPlugin
import com.modi.connect.plugins.audio.CapturePcmSourceLease
import com.modi.connect.plugins.audio.IAudioCaptureInput
import com.modi.connect.protocoladapter.ApprovedProtocolPlugin
import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.runtime.PluginRuntimeState
import com.modi.connect.runtime.PluginVersionRange
import com.modi.connect.sessions.BusinessChannelServicesPlugin
import com.modi.connect.sessions.ConfirmedConnectionDispatcher
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.ProtocolSessionOwner
import com.modi.connect.sessions.SessionDirectoryPlugin
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.TransportRuntime
import com.modi.connect.state.DurableRecoveryOperation
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.ProtectedLocalIdentity
import com.modi.connect.state.RecoveryPhase
import com.modi.connect.transports.lan.LanTransportPlugin
import com.modi.connect.transports.lan.android.AndroidLanTransportPlugin
import com.modi.connect.transports.usb.UsbTransportPlugin
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import kotlin.math.PI
import kotlin.math.sin

class MultiChannelAudioProductAdmissionTest {
    private fun trace(tag: String, step: String) {
        Log.i(tag, step)
    }

    private fun writeAtomic(dir: File, name: String, content: String) {
        File(dir, "$name.pending").apply {
            writeText(content)
            check(renameTo(File(dir, name)))
        }
    }

    private suspend fun waitFile(dir: File, name: String) {
        while (!File(dir, name).exists()) delay(20)
    }

    @Test
    fun usbContinuousRealAudioStreamAndRecoveryExhaustion(): Unit = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val tag = "MoDiUsbMultiChannel"
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "usb-multichannel-audio")
        workspace.deleteRecursively()
        check(workspace.mkdir())
        val profileDir = File(workspace, "profile")
        val usb = TransportProviderId.parse("transport.usb")
        var allCompleted = false

        try {
            val host1 = PhysicalMultiChannelAndroidHost.open(context, profileDir, frameIntervalNs = 20_000_000L)
            var host1Shutdown = false
            try {
                host1.initialize()
                val usbListener = launch { host1.listen(usb) }
                try {
                    val invitation = host1.connectionControl.prepareInvitation(host1.caller, host1.localPeer, listOf(usb))
                    try {
                        writeAtomic(workspace, "presentation", invitation.document.presentation)
                        withTimeout(45_000) { waitFile(workspace, "phase1-receiver-ready") }

                        val snap1 = withTimeout(20_000) {
                            while (host1.sessionControl.getProtocolSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(15)
                            host1.sessionControl.getProtocolSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                        }
                        val session1 = host1.sessionControl.findAuthenticatedSession(snap1.binding.sessionId)
                        withTimeout(15_000) {
                            while (session1.getSnapshot().peerCapabilities.none { it.capabilityId.value == "business.audio.receive" }) delay(15)
                        }

                        // Phase 1: Real AudioPlugin / AudioSendingInstance continuous >=3s (>=155 20ms frames) Opus stream
                        val audioReq1 = host1.audioClient.prepare(session1)
                        assertNull(host1.audioRoot.getMetrics(audioReq1))
                        host1.audioClient.startPrepared(audioReq1)

                        val metrics1 = withTimeout(20_000) {
                            while (true) {
                                val m = host1.audioRoot.getMetrics(audioReq1)
                                if (m != null && m.capturedFrames >= 155 && m.encodedPackets >= 155 && m.sentPackets >= 155 && m.isSending) {
                                    break
                                }
                                delay(25)
                            }
                            checkNotNull(host1.audioRoot.getMetrics(audioReq1))
                        }
                        trace(
                            tag,
                            "ANDROID_USB_PHASE1_METRICS captured=${metrics1.capturedFrames} encoded=${metrics1.encodedPackets} sent=${metrics1.sentPackets} isSending=${metrics1.isSending}",
                        )
                        check(File(workspace, "phase1-android-streamed").createNewFile())

                        withTimeout(25_000) { waitFile(workspace, "stop-phase1-audio") }
                        host1.audioClient.stopPrepared(audioReq1)
                        assertNull(host1.audioRoot.getMetrics(audioReq1))
                        assertEquals(BusinessInstanceState.Released, host1.audioClient.snapshot?.state)
                        check(File(workspace, "phase1-audio-stopped").createNewFile())

                        withTimeout(25_000) {
                            while (host1.sessionControl.getProtocolSessions().any {
                                it.binding.sessionId == snap1.binding.sessionId && it.phase == ProtocolSessionPhase.Authenticated
                            }) delay(20)
                        }
                        check(host1.sessionControl.closeIdleSession(snap1.binding.sessionId))
                    } finally {
                        invitation.release()
                    }

                    // Phase 2: Non-QR entry=4 TrustedReconnect + fresh real AudioSendingInstance generation
                    withTimeout(25_000) { waitFile(workspace, "phase2-ready") }
                    check(File(workspace, "phase2-listening").createNewFile())
                    withTimeout(30_000) { waitFile(workspace, "phase2-receiver-ready") }

                    val snap2 = withTimeout(20_000) {
                        while (host1.sessionControl.getProtocolSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(15)
                        host1.sessionControl.getProtocolSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                    }
                    val session2 = host1.sessionControl.findAuthenticatedSession(snap2.binding.sessionId)
                    withTimeout(15_000) {
                        while (session2.getSnapshot().peerCapabilities.none { it.capabilityId.value == "business.audio.receive" }) delay(15)
                    }

                    val audioReq2 = host1.audioClient.prepare(session2)
                    assertNull(host1.audioRoot.getMetrics(audioReq2))
                    host1.audioClient.startPrepared(audioReq2)
                    val metrics2 = withTimeout(15_000) {
                        while (true) {
                            val m = host1.audioRoot.getMetrics(audioReq2)
                            if (m != null && m.capturedFrames >= 30 && m.encodedPackets >= 30 && m.sentPackets >= 30 && m.isSending) break
                            delay(20)
                        }
                        checkNotNull(host1.audioRoot.getMetrics(audioReq2))
                    }
                    trace(
                        tag,
                        "ANDROID_USB_PHASE2_METRICS captured=${metrics2.capturedFrames} encoded=${metrics2.encodedPackets} sent=${metrics2.sentPackets} isSending=${metrics2.isSending}",
                    )
                    host1.audioClient.stopPrepared(audioReq2)
                    assertNull(host1.audioRoot.getMetrics(audioReq2))
                    check(File(workspace, "phase2-audio-done").createNewFile())

                    withTimeout(25_000) {
                        while (host1.sessionControl.getProtocolSessions().any {
                            it.binding.sessionId == snap2.binding.sessionId && it.phase == ProtocolSessionPhase.Authenticated
                        }) delay(20)
                    }
                    check(host1.sessionControl.closeIdleSession(snap2.binding.sessionId))
                } finally {
                    usbListener.cancelAndJoin()
                }

                // Shut down Android USB responder so Windows exercises 5-attempt DurableRecoveryOperation exhaustion
                withTimeout(25_000) { waitFile(workspace, "shutdown-android-for-usb-exhaustion") }
                withTimeout(20_000) { host1.shutdown() }
                host1Shutdown = true
                check(File(workspace, "android-usb-stopped").createNewFile())
                withTimeout(30_000) { waitFile(workspace, "usb-exhaustion-verified") }
                allCompleted = true
            } finally {
                if (!host1Shutdown) {
                    withTimeout(20_000) { host1.shutdown() }
                }
            }
        } finally {
            if (allCompleted) workspace.deleteRecursively()
        }
    }

    @Test
    fun lanSharedSessionMultiChannelContinuousOpusMidTransferStopAndRecoveryExhaustion(): Unit = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val tag = "MoDiLanMultiChannel"
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "lan-multichannel-audio")
        workspace.deleteRecursively()
        check(workspace.mkdir())
        val profileDir = File(workspace, "profile")
        val lan = TransportProviderId.parse("transport.lan")
        var allCompleted = false
        context.startActivity(
            android.content.Intent(context, com.modi.connect.MainActivity::class.java)
                .addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK),
        )
        delay(350)
        val powerManager = context.getSystemService(Context.POWER_SERVICE) as PowerManager
        val wakeLock = powerManager.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "MoDi:LanMultiChannelTest").apply {
            setReferenceCounted(false)
            acquire(180_000L)
        }
        val wifiLock = (context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager)
            .createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "MoDi:LanMultiChannelWifi")
            .apply {
                setReferenceCounted(false)
                acquire()
            }

        try {
            var windowsPeerOpt: PeerId? = null
            var endpointOpt: TransportEndpoint? = null
            var exhaustedCycleOpt: UUID? = null

            val host1 = PhysicalMultiChannelAndroidHost.open(context, profileDir, frameIntervalNs = 70_000_000L)
            var host1Shutdown = false
            try {
                host1.initialize()
                val presentation = withTimeout(30_000) {
                    while (!File(workspace, "phase1-presentation").exists()) delay(20)
                    File(workspace, "phase1-presentation").readText().trim()
                }
                check(File(workspace, "phase1-presentation").delete())

                val parsed = host1.connectionControl.readInvitation(host1.caller, presentation)
                val selected = parsed.endpoints.single { it.provider == lan }
                endpointOpt = selected.endpoint
                val confirmation1 = host1.connectionControl.confirmInvitation(host1.caller, presentation, selected)
                val session1: ProtocolSessionOwner
                val retained: ConfirmedConnectionDispatcher.RetainedTarget
                try {
                    session1 = host1.connectionControl.connectInvitation(host1.caller, confirmation1, presentation)
                    assertEquals(ProtocolSessionPhase.Authenticated, session1.getSnapshot().phase)
                    val foundWin = checkNotNull(session1.getLongTermPeer())
                    windowsPeerOpt = foundWin
                    host1.peers.rememberPeer(foundWin, null)
                    retained = host1.connectionControl.retainAuthenticatedTarget(host1.caller, confirmation1, session1)
                } finally {
                    host1.peers.clearTarget(host1.caller, confirmation1)
                }

                try {
                    val windowsPeer = checkNotNull(windowsPeerOpt)
                    val initialBinding = session1.getSnapshot().binding
                    val initialSessionId = initialBinding.sessionId
                    val initialConnectionId = initialBinding.connectionId

                    withTimeout(15_000) {
                        while (session1.getSnapshot().peerCapabilities.none { it.capabilityId.value == "business.audio.receive" } ||
                            session1.getSnapshot().peerCapabilities.none { it.capabilityId.value == "sample.peer" } ||
                            session1.getSnapshot().peerCapabilities.none { it.capabilityId.value == "plugin.install-coordination" }
                        ) delay(15)
                    }

                    val compScope = com.modi.connect.runtime.OwnedResourceScope()
                    host1.companionExchange.attach(initialBinding, checkNotNull(session1.getCompanionSession()), compScope)
                    try {
                        // 1. Companion Session bidirectional verification on the shared LAN session
                        val compPlugin = PluginId.parse("community.companion")
                        val compReq = ProtocolCompanionRequest(
                            initialBinding,
                            UUID.randomUUID(),
                            compPlugin,
                            "https://github.com/community/companion",
                            listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.companion"), "^0.1.0", compPlugin)),
                        )
                        host1.companionExchange.sendRequest(compReq)
                        withTimeout(15_000) {
                            while (host1.companionExchange.getRemoteDecisions(initialBinding)
                                    .none { it.requestId == compReq.requestId && it.phase == PluginCompanionPhase.AwaitingConsent }
                            ) delay(15)
                        }
                        withTimeout(20_000) { waitFile(workspace, "lan-phase1-ready") }
                        assertTrue(
                            host1.companions.getSnapshots().any {
                                it.binding == initialBinding && it.phase == PluginCompanionPhase.Ready
                            },
                        )
                        trace(tag, "ANDROID_LAN_COMPANION bidirectional AwaitingConsent + Ready verified")

                    // 2. Open concurrent Duplex sample/primary AND real AudioSendingInstance (audio/primary) on ONE LAN UDP session
                    val sampleController = host1.host.createBusiness(SamplePeerTransferPlugin.id, BusinessScope.forPeer(windowsPeer))
                    val sampleOwner = host1.host.snapshots.single { it.id == SamplePeerTransferPlugin.id }.instanceId
                    val sampleBind = host1.businessChannels.bind(
                        sampleOwner,
                        BusinessInstanceRequest(sampleController.snapshot.id, sampleController.snapshot.scope, sampleController.snapshot.generation),
                        session1,
                    )
                    try {
                        sampleController.start()
                        trace(tag, "STEP sample/primary Duplex opened on Android")
                        val sampleLane = host1.samplePlugin.lanes.getValue(sampleController.snapshot.id)
                        sampleLane.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("sample.mode", "shared-lan-file-transfer"))))
                        trace(tag, "STEP sample.mode updated, waiting for sample.ack")
                        withTimeout(10_000) {
                            sampleLane.watchPeerProperties().first { props ->
                                props.values.singleOrNull { it.name == "sample.ack" }?.value == "ready"
                            }
                        }
                        trace(tag, "STEP sample.ack received, starting audioClient")

                        val audioReq1 = host1.audioClient.prepare(session1)
                        assertNull(host1.audioRoot.getMetrics(audioReq1))
                        host1.audioClient.startPrepared(audioReq1)
                        trace(tag, "STEP audioClient started, beginning 12 chunks")

                        val sha = MessageDigest.getInstance("SHA-256")
                        val chunkStream = sampleLane.receiveMessages()
                        val ackCollector = kotlinx.coroutines.channels.Channel<Pair<ChannelSequence?, String>>(32)
                        val ackJob = launch {
                            chunkStream.collect { msg ->
                                ackCollector.send(msg.sequence to msg.payload.decodeToString())
                            }
                        }
                        try {
                            // Transfer chunks 0..11 paced across the continuous >=155-frame Opus stream
                            for (chunkIndex in 0 until 12) {
                                delay(350)
                                val chunk = deterministicChunk(chunkIndex)
                                sha.update(chunk)
                                sampleLane.send(chunk)
                                val (seq, ackText) = withTimeout(10_000) { ackCollector.receive() }
                                assertEquals(ChannelSequence.from((chunkIndex + 1).toULong(), 64), seq)
                                assertEquals("chunk-ack-$chunkIndex", ackText)
                            }

                            val lanMetrics1 = withTimeout(30_000) {
                                while (true) {
                                    val m = host1.audioRoot.getMetrics(audioReq1)
                                    if (m != null && m.capturedFrames >= 155 && m.encodedPackets >= 155 && m.sentPackets >= 155 && m.isSending) break
                                    delay(25)
                                }
                                checkNotNull(host1.audioRoot.getMetrics(audioReq1))
                            }
                            assertSameSingleSession(host1, initialSessionId, initialConnectionId)
                            trace(
                                tag,
                                "ANDROID_LAN_PHASE1_METRICS captured=${lanMetrics1.capturedFrames} encoded=${lanMetrics1.encodedPackets} sent=${lanMetrics1.sentPackets} isSending=${lanMetrics1.isSending} session=${initialSessionId.value} conn=${initialConnectionId.value}",
                            )
                            check(File(workspace, "lan-phase1-midstream-verified").createNewFile())

                            // 3. Stop AudioSendingInstance mid-transfer; verify exact same SessionId & ConnectionId & Duplex sample/primary completes chunks 12..23!
                            withTimeout(25_000) { waitFile(workspace, "stop-lan-audio-midtransfer") }
                            host1.audioClient.stopPrepared(audioReq1)
                            assertNull(host1.audioRoot.getMetrics(audioReq1))
                            assertEquals(BusinessInstanceState.Released, host1.audioClient.snapshot?.state)
                            assertSameSingleSession(host1, initialSessionId, initialConnectionId)

                            withTimeout(20_000) { waitFile(workspace, "lan-audio-stopped-ack") }
                            for (chunkIndex in 12 until 24) {
                                val chunk = deterministicChunk(chunkIndex)
                                sha.update(chunk)
                                sampleLane.send(chunk)
                                val (seq, ackText) = withTimeout(10_000) { ackCollector.receive() }
                                assertEquals(ChannelSequence.from((chunkIndex + 1).toULong(), 64), seq)
                                assertEquals("chunk-ack-$chunkIndex", ackText)
                            }

                            val expectedShaHex = sha.digest().joinToString("") { "%02x".format(it) }
                            sampleLane.send(expectedShaHex.encodeToByteArray())
                            val (digestSeq, digestAck) = withTimeout(10_000) { ackCollector.receive() }
                            assertEquals(ChannelSequence.from(25uL, 64), digestSeq)
                            assertEquals("digest-verified:$expectedShaHex", digestAck)
                            assertSameSingleSession(host1, initialSessionId, initialConnectionId)
                            trace(tag, "ANDROID_LAN_SHARED_LEASE_TRANSFER_COMPLETE chunks=24 bytes=24576 sha256=$expectedShaHex")

                            // Restart fresh AudioSendingInstance on the SAME shared LAN session while Duplex stays alive
                            withTimeout(20_000) { waitFile(workspace, "lan-receiver2-ready") }
                            val audioReq2 = host1.audioClient.prepare(session1)
                            assertNull(host1.audioRoot.getMetrics(audioReq2))
                            host1.audioClient.startPrepared(audioReq2)
                            val lanMetrics2 = withTimeout(15_000) {
                                while (true) {
                                    val m = host1.audioRoot.getMetrics(audioReq2)
                                    if (m != null && m.capturedFrames >= 30 && m.encodedPackets >= 30 && m.sentPackets >= 30 && m.isSending) break
                                    delay(20)
                                }
                                checkNotNull(host1.audioRoot.getMetrics(audioReq2))
                            }
                            sampleLane.send("post-audio-restart-check".encodeToByteArray())
                            val (postSeq, postAck) = withTimeout(10_000) { ackCollector.receive() }
                            assertEquals(ChannelSequence.from(26uL, 64), postSeq)
                            assertEquals("post-audio-restart-ack", postAck)
                            assertSameSingleSession(host1, initialSessionId, initialConnectionId)
                            trace(
                                tag,
                                "ANDROID_LAN_PHASE2_RESTART_METRICS captured=${lanMetrics2.capturedFrames} sent=${lanMetrics2.sentPackets} isSending=${lanMetrics2.isSending}",
                            )

                            host1.audioClient.stopPrepared(audioReq2)
                            assertNull(host1.audioRoot.getMetrics(audioReq2))
                        } finally {
                            ackJob.cancelAndJoin()
                        }
                        sampleController.stop()
                        sampleController.release()
                    } finally {
                        sampleBind.close()
                    }

                    } finally {
                        host1.companionExchange.closeRoute(initialBinding)
                        compScope.stop()
                    }

                    check(File(workspace, "lan-phase2-complete").createNewFile())
                    withTimeout(25_000) { waitFile(workspace, "start-lan-recovery") }
                    check(host1.sessionControl.closeIdleSession(initialSessionId))

                    // 4. DurableRecoveryOperation: 2 failed attempts while responder down -> bring responder back before attempt 5 -> recover on attempt 3 -> continueAfterSuccess() -> 5 failed attempts -> Exhausted -> non-reset on duplicate discovery & cold restart
                    val cycle1 = host1.state.beginManualRecovery("client.audio", windowsPeer, lan)
                    val cycle1Attempts = AtomicInteger(0)
                    val cycle1Notifications = AtomicInteger(0)
                    var recoveredSession: ProtocolSessionOwner? = null

                    val episode1 = DurableRecoveryOperation(
                        host1.state,
                        "client.audio",
                        authorized = {
                            host1.host.isCurrentPlugin(host1.caller) &&
                                host1.peers.getSnapshot().peers.any { it.id == windowsPeer && it.trust == PeerTrustState.Remembered }
                        },
                        cleanup = {
                            if (host1.state.getSnapshot().recoveries.single { it.scope == "client.audio" }.attempts == 2) {
                                check(File(workspace, "bring-up-lan-responder").createNewFile())
                                withTimeout(20_000) { waitFile(workspace, "lan-responder-up") }
                            }
                        },
                        restore = {
                            cycle1Attempts.incrementAndGet()
                            val attemptSession = try {
                                withTimeout(400) { host1.connectionControl.connectRetained(host1.caller, retained) }
                            } catch (timeout: TimeoutCancellationException) {
                                currentCoroutineContext().ensureActive()
                                throw IOException("LAN entry=4 attempt timed out", timeout)
                            }
                            recoveredSession = attemptSession
                            attemptSession.getSnapshot().phase == ProtocolSessionPhase.Authenticated &&
                                attemptSession.getLongTermPeer() == windowsPeer
                        },
                        notify = { cycle1Notifications.incrementAndGet() },
                        retryDelayMillis = 40,
                    )

                    assertTrue("Expected recovery before attempt 5 to succeed on attempt 3", episode1.run())
                    assertEquals(3, cycle1Attempts.get())
                    assertEquals(0, cycle1Notifications.get())
                    assertEquals(RecoveryPhase.Succeeded, host1.state.getSnapshot().recoveries.single { it.scope == "client.audio" }.phase)
                    val activeRecovered = checkNotNull(recoveredSession)
                    assertEquals(ProtocolSessionPhase.Authenticated, activeRecovered.getSnapshot().phase)
                    trace(tag, "ANDROID_LAN_RECOVERY_BEFORE_5 succeeded on attempt=${cycle1Attempts.get()} cycle1=$cycle1")

                    // Renew authenticated recovery budget for subsequent disconnect
                    val cycle2Attempts = AtomicInteger(0)
                    val cycle2Notifications = AtomicInteger(0)
                    val episode2 = episode1.continueAfterSuccess()
                    val renewedSnap = host1.state.getSnapshot().recoveries.single { it.scope == "client.audio" }
                    assertTrue(renewedSnap.cycle != cycle1)
                    assertEquals(0, renewedSnap.attempts)
                    assertEquals(RecoveryPhase.Allowed, renewedSnap.phase)
                    assertFalse(renewedSnap.notificationClaimed)
                    exhaustedCycleOpt = renewedSnap.cycle

                    // Disconnect and stop responder permanently -> run fresh 5-attempt budget to Exhausted
                    check(host1.sessionControl.closeIdleSession(activeRecovered.getSnapshot().binding.sessionId))
                    check(File(workspace, "stop-lan-responder-permanently").createNewFile())
                    withTimeout(20_000) { waitFile(workspace, "lan-responder-stopped-permanently") }

                    val episode2Fresh = DurableRecoveryOperation(
                        host1.state,
                        "client.audio",
                        authorized = {
                            host1.host.isCurrentPlugin(host1.caller) &&
                                host1.peers.getSnapshot().peers.any { it.id == windowsPeer && it.trust == PeerTrustState.Remembered }
                        },
                        cleanup = {},
                        restore = {
                            cycle2Attempts.incrementAndGet()
                            try {
                                withTimeout(350) { host1.connectionControl.connectRetained(host1.caller, retained) }
                                true
                            } catch (timeout: TimeoutCancellationException) {
                                currentCoroutineContext().ensureActive()
                                throw IOException("LAN entry=4 attempt timed out", timeout)
                            }
                        },
                        notify = { cycle2Notifications.incrementAndGet() },
                        retryDelayMillis = 35,
                    )
                    episode1.stop()

                    assertFalse("Expected 5 failed attempts to exhaust recovery", episode2Fresh.run())
                    assertEquals(5, cycle2Attempts.get())
                    assertEquals(1, cycle2Notifications.get())
                    val exhaustedSnap = host1.state.getSnapshot().recoveries.single { it.scope == "client.audio" }
                    assertEquals(RecoveryPhase.Exhausted, exhaustedSnap.phase)
                    assertEquals(5, exhaustedSnap.attempts)
                    assertTrue(exhaustedSnap.notificationClaimed)

                    // FiveFailuresDoNotResetOnRediscovery: duplicate discovery observations must NOT reset or spin
                    val endpoint = checkNotNull(endpointOpt)
                    host1.peers.openSource(lan).use { disc ->
                        for (rev in 1L..3L) {
                            disc.observe("win-lan-dup", rev, endpoint, "MoDi-Win", windowsPeer)
                        }
                        assertEquals(1, host1.peers.getSnapshot().observations.size)
                        assertFalse(episode2Fresh.run())
                        assertFalse(episode2.run())
                        assertEquals(5, cycle2Attempts.get())
                        assertEquals(1, cycle2Notifications.get())
                        val afterDup = host1.state.getSnapshot().recoveries.single { it.scope == "client.audio" }
                        assertEquals(exhaustedCycleOpt, afterDup.cycle)
                        assertEquals(RecoveryPhase.Exhausted, afterDup.phase)
                        assertEquals(5, afterDup.attempts)
                    }
                    trace(
                        tag,
                        "ANDROID_LAN_RECOVERY_EXHAUSTED attempts=${cycle2Attempts.get()} notifications=${cycle2Notifications.get()} cycle=${exhaustedSnap.cycle}",
                    )
                } finally {
                    host1.connectionControl.releaseRetainedTarget(host1.caller, retained)
                }

                withTimeout(20_000) { host1.shutdown() }
                host1Shutdown = true
            } finally {
                if (!host1Shutdown) {
                    withTimeout(20_000) { host1.shutdown() }
                }
            }

            // Cold host restart must preserve Exhausted (attempts=5) and make 0 additional attempts on rediscovery
            val hostCold = PhysicalMultiChannelAndroidHost.open(context, profileDir)
            try {
                hostCold.initialize()
                val coldSnap = hostCold.state.getSnapshot().recoveries.single { it.scope == "client.audio" }
                assertEquals(checkNotNull(exhaustedCycleOpt), coldSnap.cycle)
                assertEquals(RecoveryPhase.Exhausted, coldSnap.phase)
                assertEquals(5, coldSnap.attempts)
                assertTrue(coldSnap.notificationClaimed)

                val coldAttempts = AtomicInteger(0)
                val coldNotifications = AtomicInteger(0)
                val coldOp = DurableRecoveryOperation(
                    hostCold.state,
                    "client.audio",
                    authorized = { true },
                    cleanup = {},
                    restore = { coldAttempts.incrementAndGet(); true },
                    notify = { coldNotifications.incrementAndGet() },
                    retryDelayMillis = 0,
                )
                hostCold.peers.openSource(lan).use { disc ->
                    disc.observe("win-lan-cold", 1L, checkNotNull(endpointOpt), "MoDi-Win", checkNotNull(windowsPeerOpt))
                    assertFalse(coldOp.run())
                }
                assertEquals(0, coldAttempts.get())
                assertEquals(0, coldNotifications.get())
                assertEquals(RecoveryPhase.Exhausted, hostCold.state.getSnapshot().recoveries.single { it.scope == "client.audio" }.phase)
                trace(tag, "ANDROID_LAN_COLD_RESTART_NON_RESET verified attempts=0 phase=Exhausted")
                allCompleted = true
            } finally {
                withTimeout(20_000) { hostCold.shutdown() }
            }
        } finally {
            if (wifiLock.isHeld) wifiLock.release()
            if (wakeLock.isHeld) wakeLock.release()
            if (allCompleted) workspace.deleteRecursively()
        }
    }

    private fun deterministicChunk(chunkIndex: Int): ByteArray =
        ByteArray(1024) { offset -> ((chunkIndex * 31 + offset * 17 + 0x5A) and 0xFF).toByte() }

    private fun assertSameSingleSession(
        host: PhysicalMultiChannelAndroidHost,
        expectedSession: com.modi.connect.core.connectivity.SessionId,
        expectedConnection: com.modi.connect.core.plugins.ConnectionId,
    ) {
        val sessions = host.sessionControl.getProtocolSessions()
        assertEquals(1, sessions.size)
        val snap = sessions.single()
        assertEquals(ProtocolSessionPhase.Authenticated, snap.phase)
        assertEquals(expectedSession, snap.binding.sessionId)
        assertEquals(expectedConnection, snap.binding.connectionId)
    }

    private class PhysicalMultiChannelAndroidHost private constructor(
        val state: NextCoreStateStore,
        context: Context,
        identity: ProtectedLocalIdentity,
        frameIntervalNs: Long,
    ) {
        val localPeer = PeerId.parse(state.getSnapshot().localPeer)
        val peers = PeerDirectory(StatePeerMemoryStore(state))
        val sessions = SessionRegistry(localPeer)
        val connections = ConnectionLeasePool(sessions)
        val protocol = ApprovedProtocolPlugin(localPeer, ProductProtocolAdmissionAuthority(state, identity)) {
            SystemClock.elapsedRealtimeNanos() / 1_000
        }
        lateinit var host: PluginRuntimeHost
        val callerPlugin = ProbeCallerPlugin()
        val caller get() = callerPlugin.instanceId
        val companions = PluginCompanionCoordinator(
            protocol::isCurrentAuthenticated,
            { _, _, _ -> error("No remote DEX download in hardware test") },
            { _, _ -> PluginImportResult.success("ok") },
            getLocalCapabilities = { host.getPublishedCapabilities() },
        )
        val companionExchange = PluginCompanionExchange(companions, protocol::isCurrentAuthenticated, pollMillis = 20)
        val transports = TransportRuntime { host.isCurrentPlugin(it) }
        val sessionControl = SessionDirectoryPlugin(
            sessions,
            connections,
            protocol,
            { host.snapshots.single { it.id.value == "core.protocol" && it.state == PluginRuntimeState.Initialized }.instanceId },
            { binding -> companionExchange.closeRoute(binding); companions.revokeBinding(binding); Unit },
            { session, resources ->
                session.publishLocalCapabilities(host::getPublishedCapabilities, resources)
                Unit
            },
        )
        val connectionControl = ConfirmedConnectionDispatcher(
            peers,
            transports,
            connections,
            sessionControl,
            protocol,
            confirmInvitation = peers::confirmInvitationTarget,
        ) { host.isCurrentPlugin(it) }
        val businessChannels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, ::authorizeBusinessChannel)
        val audioRoot = AudioPlugin { SystemClock.elapsedRealtimeNanos() }
        val audioPlatform = AndroidAudioServicesPlugin {
            CapturePcmSourceLease(listOf(SyntheticSineCaptureInput(frameIntervalNs)), configuredRoute = 1)
        }
        val audioClient = ProductBusinessPlugin({ host }, businessChannels, AudioPlugin.declaration.id)
        val samplePlugin = SamplePeerTransferPlugin()
        val nativeLan = AndroidLanTransportPlugin(context, "0.0.0.0", 0)
        val nativeUsb = UsbTransportPlugin(0)

        init {
            val lanDecl = LanTransportPlugin.declaration
            val usbDecl = UsbTransportPlugin.declaration
            host = PluginRuntimeHost(
                listOf(
                    HostPluginDefinition(ProbeCallerPlugin.declaration, { callerPlugin }),
                    HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { businessChannels }),
                    HostPluginDefinition(AndroidAudioServicesPlugin.declaration, { audioPlatform }),
                    HostPluginDefinition(ProductBusinessPlugin.declaration(AudioPlugin.declaration.id), { audioClient }),
                    HostPluginDefinition(AudioPlugin.declaration, { audioRoot }),
                    HostPluginDefinition(SamplePeerTransferPlugin.declaration, { samplePlugin }),
                    HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { connectionControl }),
                    HostPluginDefinition(TransportRuntime.declaration, { transports }),
                    HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(peers) }),
                    HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
                    HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessionControl }),
                    HostPluginDefinition(lanDecl, { nativeLan }, attachNative = { p, r -> transports.attach(lanDecl, p, r) }),
                    HostPluginDefinition(usbDecl, { nativeUsb }, attachNative = { p, r -> transports.attach(usbDecl, p, r) }),
                ),
            )
        }

        private fun authorizeBusinessChannel(
            owner: com.modi.connect.core.plugins.PluginInstanceId,
            purpose: CapabilityId,
            session: ProtocolSessionSnapshot,
        ): Boolean {
            val identity = host.snapshots.singleOrNull { it.instanceId == owner && it.state == PluginRuntimeState.Initialized } ?: return false
            val manifest = host.declarations.singleOrNull { it.id == identity.id } ?: return false
            return purpose in manifest.providedCapabilities && manifest.remoteRequirements.filterNotNull().all { requirement ->
                session.peerCapabilities.count {
                    it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion)
                } == 1
            }
        }

        suspend fun initialize() = host.initialize()

        suspend fun listen(provider: TransportProviderId) {
            connectionControl.listen(caller, provider) { session ->
                session.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
            }
        }

        suspend fun shutdown() {
            try {
                companionExchange.shutdown()
                companions.shutdown()
                host.shutdown()
            } finally {
                peers.close()
                state.close()
            }
        }

        companion object {
            fun open(context: Context, ownedProfileRoot: File, frameIntervalNs: Long = 20_000_000L): PhysicalMultiChannelAndroidHost {
                ownedProfileRoot.mkdirs()
                val canonical = ownedProfileRoot.canonicalFile
                val crypto = ApprovedProtocolPlugin.getIntegrationIdentityCrypto()
                val protection = AndroidIdentityProtection()
                val identity = ProtectedLocalIdentity(canonical, protection::protect, protection::unprotect, crypto.publicKey, crypto.sign)
                val state = NextCoreStateStore.openBound(canonical, identity, crypto.initialPeerId)
                return try {
                    PhysicalMultiChannelAndroidHost(state, context.applicationContext, identity, frameIntervalNs)
                } catch (error: Throwable) {
                    state.close()
                    throw error
                }
            }
        }
    }

    private class SyntheticSineCaptureInput(private val frameIntervalNs: Long = 20_000_000L) : IAudioCaptureInput {
        private val gate = Object()
        @Volatile private var stopped = false
        private var startNs = 0L
        private var frameIndex = 0L

        override fun prepare(): Boolean = true

        override fun start(): Boolean {
            synchronized(gate) {
                stopped = false
                startNs = SystemClock.elapsedRealtimeNanos()
                frameIndex = 0L
            }
            return true
        }

        override fun warmup() = Unit
        override fun restart(): Boolean = true
        override fun reapplyGain() = Unit

        override fun stop() {
            synchronized(gate) {
                stopped = true
                gate.notifyAll()
            }
        }

        override fun release() = stop()

        override fun readFrame(buffer: ByteArray, offset: Int, count: Int): Int {
            val samples = 960
            val frameBytes = samples * 2
            require(count >= frameBytes)
            val idx: Long
            synchronized(gate) {
                if (stopped) return 0
                val targetNs = startNs + frameIndex * frameIntervalNs
                while (!stopped) {
                    val remainingNs = targetNs - SystemClock.elapsedRealtimeNanos()
                    if (remainingNs <= 0L) break
                    gate.wait(remainingNs / 1_000_000L, (remainingNs % 1_000_000L).toInt())
                }
                if (stopped) return 0
                idx = frameIndex++
            }
            for (i in 0 until samples) {
                val phase = 2.0 * PI * 440.0 * (idx * samples + i) / 48_000.0
                val sample = (sin(phase) * 12_000.0).toInt().toShort().toInt()
                buffer[offset + i * 2] = (sample and 0xFF).toByte()
                buffer[offset + i * 2 + 1] = ((sample ushr 8) and 0xFF).toByte()
            }
            return frameBytes
        }
    }

    private class SamplePeerTransferPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability {
        companion object {
            val id = PluginId.parse("community.sample.peer")
            val capability = CapabilityId.parse("sample.peer")
            val declaration = PluginManifest(
                id,
                "community.test",
                "0.1.0",
                "^0.1.21",
                deployment = PluginDeployment.Coordinated,
                roles = listOf(PluginRole.Business),
                providedCapabilities = listOf(capability),
                providedServices = listOf(ProvidedService(capability, "0.1.0")),
                serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")),
                remoteRequirements = listOf(RemoteCapabilityRequirement(capability, "^0.1.0")),
            )
        }

        val lanes = ConcurrentHashMap<BusinessInstanceId, IChannelMessageLease>()
        override fun getContract() = ProvidedService(capability, "0.1.0")
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(capability, IBusinessCapability::class.java) { this }
        }

        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit

        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            private var factory: IServiceLease<IChannelFactory>? = null
            private var lane: IChannelMessageLease? = null

            @Volatile
            override var snapshot = BusinessInstanceSnapshot(
                context.request.id,
                context.request.scope,
                context.request.generation,
                BusinessInstanceState.Created,
            )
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
                lane = null
                factory?.release()
                factory = null
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class ProbeCallerPlugin : IPlugin {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("core.probe-caller"),
                "modi.core",
                "0.1.0",
                "^0.1.24",
                roles = listOf(PluginRole.CoreService),
                packageDependencies = listOf(
                    PackageDependency(PluginId.parse("core.connections"), "*"),
                    PackageDependency(PluginId.parse("core.peers"), "*"),
                ),
            )
        }

        private var instanceIdOpt: com.modi.connect.core.plugins.PluginInstanceId? = null
        val instanceId: com.modi.connect.core.plugins.PluginInstanceId
            get() = checkNotNull(instanceIdOpt)

        override suspend fun initialize(context: IPluginContext) {
            instanceIdOpt = context.instanceId
        }

        override suspend fun release() = Unit
    }
}
