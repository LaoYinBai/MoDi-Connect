package com.modi.connect.platform.runtime

import android.util.Log
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.BuildConfig
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.ChannelProperty
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.peers.PeerTrustState
import com.modi.connect.core.plugins.BusinessInstanceId
import com.modi.connect.core.plugins.BusinessInstanceRequest
import com.modi.connect.core.plugins.BusinessScope
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.ExecutionGeneration
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolInvitationEndpoint
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.runtime.OwnedResourceScope
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.time.Instant

class DurableReconnectProductAdmissionTest {
    private fun trace(tag: String, step: String) {
        Log.i(tag, step)
    }

    private fun writeAtomic(dir: File, name: String, content: String) {
        File(dir, "$name.pending").apply {
            writeText(content)
            check(renameTo(File(dir, name)))
        }
    }

    @Test
    fun usbQrThenRestartAuthorizedRecoveryAudioAndRevocation(): Unit = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val tag = "MoDiUsbReconnect"
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "usb-entry4-reconnect")
        check(workspace.mkdir())
        val profileDir = File(workspace, "profile")
        val usb = TransportProviderId.parse("transport.usb")
        var allReleased = false

        try {
            var androidPeerOpt: PeerId? = null
            var windowsPeerOpt: PeerId? = null

            // Phase 1: Initial QR pairing (entry=1) and durable trust persistence, followed by full host shutdown.
            val core1 = NextCoreProductComposition.open(context, profileDir)
            var phase1Released = false
            var phase1Failure: Throwable? = null
            try {
                core1.initialize()
                androidPeerOpt = core1.localPeer
                val connections = core1.peerConnections
                val listener = launch { connections.listen(usb) }
                try {
                    val invitation = connections.createInvitation(listOf(usb))
                    try {
                        writeAtomic(workspace, "presentation", invitation.document.presentation)
                        val session1 = withTimeout(60_000) {
                            while (connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(20)
                            connections.getSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                        }
                        val foundWindows = session1.binding.expectedPeer
                        windowsPeerOpt = foundWindows
                        withTimeout(10_000) {
                            while (core1.peers.getSnapshot().peers.none { it.id == foundWindows && it.trust == PeerTrustState.Remembered }) delay(20)
                        }
                        check(core1.state.getSnapshot().admissions?.size == 1)
                        trace(tag, "Phase 1 QR authenticated and durable admission persisted")
                        check(File(workspace, "phase1-authenticated").createNewFile())
                        withTimeout(30_000) {
                            while (connections.getSessions().any {
                                it.binding.sessionId == session1.binding.sessionId && it.phase == ProtocolSessionPhase.Authenticated
                            }) delay(20)
                        }
                        check(connections.closeIdleSession(session1.binding.sessionId))
                    } finally {
                        invitation.close()
                    }
                } finally {
                    listener.cancelAndJoin()
                }
            } catch (error: Throwable) {
                phase1Failure = error
                throw error
            } finally {
                try {
                    withTimeout(20_000) { core1.shutdown() }
                    phase1Released = true
                } catch (cleanup: Throwable) {
                    phase1Failure?.addSuppressed(cleanup) ?: throw cleanup
                }
            }
            val androidPeer = checkNotNull(androidPeerOpt)
            val windowsPeer = checkNotNull(windowsPeerOpt)
            check(phase1Released)
            check(File(workspace, "phase1-host-stopped").createNewFile())
            trace(tag, "Phase 1 Android host completely shut down")
            withTimeout(20_000) { while (!File(workspace, "phase1-win-stopped").exists()) delay(20) }

            // Phase 2: Cold reopen from same persistent profile -> non-QR AuthorizedRecovery (entry=4) + Opus audio + revocation.
            val core2 = NextCoreProductComposition.open(context, profileDir)
            var phase2Failure: Throwable? = null
            try {
                core2.initialize()
                check(core2.localPeer == androidPeer)
                check(core2.peers.getSnapshot().peers.any { it.id == windowsPeer && it.trust == PeerTrustState.Remembered })
                check(core2.state.getSnapshot().admissions?.size == 1)
                trace(tag, "Phase 2 Android host reopened durable identity and remembered admission")

                val connections = core2.peerConnections
                val listener = launch { connections.listen(usb) }
                try {
                    val rawEndpoint = core2.transports.prepareLocalEndpoints(usb).single()
                    writeAtomic(workspace, "phase2-endpoint", "${androidPeer.value}|${rawEndpoint.value}")

                    // 2a: Cold-restart ExplicitTarget entry=4 reconnect + Opus audio channel.
                    val session2 = withTimeout(60_000) {
                        while (connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(20)
                        connections.getSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                    }
                    check(session2.binding.expectedPeer == windowsPeer)
                    check(core2.state.getSnapshot().admissions?.size == 1)
                    trace(tag, "Phase 2a non-QR entry=4 session authenticated on Android responder")

                    withTimeout(40_000) {
                        while (!File(workspace, "phase2-receiver-ready").exists()) delay(20)
                        val active = core2.sessionControl.findAuthenticatedSession(session2.binding.sessionId)
                        val owner = core2.host.snapshots.single {
                            it.id == com.modi.connect.plugins.audio.AudioPlugin.declaration.id
                        }.instanceId
                        val request = BusinessInstanceRequest(
                            BusinessInstanceId.new(),
                            BusinessScope.forPeer(session2.binding.expectedPeer),
                            ExecutionGeneration.from(1),
                        )
                        val scope = OwnedResourceScope()
                        try {
                            val lane = active.openChannel(
                                owner,
                                request,
                                ChannelId.parse("audio/primary"),
                                CapabilityId.parse("business.audio.send"),
                                ChannelFlowDirection.SendOnly,
                                scope,
                            )
                            lane.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route", "1"))))
                            val ack = lane.watchPeerProperties().first()
                            check(ack.values == listOf(ChannelProperty("audio.route-ack", "1")))
                            repeat(10) {
                                lane.send(byteArrayOf(0xf8.toByte(), 0xff.toByte(), 0xfe.toByte()))
                                delay(20)
                            }
                            lane.watchPeerProperties().collect {}
                        } finally {
                            scope.stop()
                        }
                    }
                    trace(tag, "Phase 2a Opus audio route, payload and Channel release completed over entry=4")
                    check(File(workspace, "phase2-audio-done").createNewFile())

                    withTimeout(30_000) {
                        while (connections.getSessions().any {
                            it.binding.sessionId == session2.binding.sessionId && it.phase == ProtocolSessionPhase.Authenticated
                        }) delay(20)
                    }
                    check(connections.closeIdleSession(session2.binding.sessionId))
                    check(connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })

                    // 2b: TrustedReconnect (RetainedTarget) entry=4 reconnect + close.
                    check(File(workspace, "phase2b-ready").createNewFile())
                    val session2b = withTimeout(40_000) {
                        while (connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(20)
                        connections.getSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                    }
                    check(session2b.binding.expectedPeer == windowsPeer)
                    trace(tag, "Phase 2b TrustedReconnect entry=4 session authenticated")
                    check(File(workspace, "phase2b-authenticated").createNewFile())
                    withTimeout(30_000) {
                        while (connections.getSessions().any {
                            it.binding.sessionId == session2b.binding.sessionId && it.phase == ProtocolSessionPhase.Authenticated
                        }) delay(20)
                    }
                    check(connections.closeIdleSession(session2b.binding.sessionId))
                    check(connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })

                    // Phase 3: Revoke Windows peer on Android and verify subsequent entry=4 reconnect is rejected.
                    val failuresBefore = core2.connectionControl.getListenerFailures().size
                    connections.forgetPeer(windowsPeer)
                    check(core2.peers.getSnapshot().peers.single { it.id == windowsPeer }.trust == PeerTrustState.Revoked)
                    check(File(workspace, "phase3-revoked").createNewFile())

                    withTimeout(30_000) {
                        while (!File(workspace, "phase3-done").exists()) delay(20)
                    }
                    withTimeout(5_000) {
                        while (core2.connectionControl.getListenerFailures().size <= failuresBefore) delay(20)
                    }
                    check(connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                    trace(tag, "Phase 3 revoked USB peer cryptographically rejected by Android responder")
                } finally {
                    listener.cancelAndJoin()
                }
            } catch (error: Throwable) {
                phase2Failure = error
                Log.e(tag, "USB durable reconnect test failed", error)
                throw error
            } finally {
                try {
                    withTimeout(20_000) { core2.shutdown() }
                    allReleased = true
                } catch (cleanup: Throwable) {
                    phase2Failure?.addSuppressed(cleanup) ?: throw cleanup
                }
            }
        } finally {
            if (allReleased) check(workspace.deleteRecursively())
        }
    }

    @Test
    fun lanQrThenRestartAuthorizedRecoveryAndRevocation(): Unit = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val tag = "MoDiLanReconnect"
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "lan-entry4-reconnect")
        check(workspace.mkdir())
        val profileDir = File(workspace, "profile")
        val lan = TransportProviderId.parse("transport.lan")
        var allReleased = false

        try {
            var androidPeerOpt: PeerId? = null
            var windowsPeerOpt: PeerId? = null
            var lanEndpointOpt: TransportEndpoint? = null

            // Phase 1: Initial QR pairing (entry=1) over explicit LAN UDP 51485, then full Android host shutdown.
            val core1 = NextCoreProductComposition.open(context, profileDir)
            var phase1Released = false
            var phase1Failure: Throwable? = null
            try {
                core1.initialize()
                val currentAndroid = core1.localPeer
                androidPeerOpt = currentAndroid
                val invitationFile = File(workspace, "phase1-presentation")
                withTimeout(30_000) { while (!invitationFile.exists()) delay(20) }
                val presentation = invitationFile.readText().trimEnd()
                check(invitationFile.delete())

                val commands = core1.peerConnections
                val target = commands.readInvitation(presentation)
                val selected = target.endpoints.single { it.provider == lan }
                lanEndpointOpt = selected.endpoint
                val session1 = commands.connectInvitation(presentation, selected)
                check(session1.phase == ProtocolSessionPhase.Authenticated)
                val foundWindows = session1.binding.expectedPeer
                windowsPeerOpt = foundWindows
                check(core1.peers.getSnapshot().peers.any { it.id == foundWindows && it.trust == PeerTrustState.Remembered })
                check(core1.state.getSnapshot().admissions?.size == 1)
                trace(tag, "Phase 1 LAN QR authenticated and durable admission persisted")

                check(commands.closeIdleSession(session1.binding.sessionId))
                check(commands.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                writeAtomic(workspace, "phase1-done", currentAndroid.value)
            } catch (error: Throwable) {
                phase1Failure = error
                throw error
            } finally {
                try {
                    withTimeout(20_000) { core1.shutdown() }
                    phase1Released = true
                } catch (cleanup: Throwable) {
                    phase1Failure?.addSuppressed(cleanup) ?: throw cleanup
                }
            }
            val androidPeer = checkNotNull(androidPeerOpt)
            val windowsPeer = checkNotNull(windowsPeerOpt)
            val lanEndpoint = checkNotNull(lanEndpointOpt)
            check(phase1Released)
            trace(tag, "Phase 1 Android LAN host completely shut down")

            // Phase 2: Cold reopen from same persistent profile -> non-QR entry=4 over UDP 51485 + revocation rejection.
            withTimeout(30_000) { while (!File(workspace, "phase2-ready").exists()) delay(20) }
            val core2 = NextCoreProductComposition.open(context, profileDir)
            var phase2Failure: Throwable? = null
            try {
                core2.initialize()
                check(core2.localPeer == androidPeer)
                check(core2.peers.getSnapshot().peers.any { it.id == windowsPeer && it.trust == PeerTrustState.Remembered })
                check(core2.state.getSnapshot().admissions?.size == 1)

                val caller = core2.host.snapshots.single { it.id.value == "core.client-connections" }.instanceId
                val confirmation = core2.peers.confirmInvitationTarget(
                    caller,
                    windowsPeer,
                    ProtocolInvitationEndpoint(lan, lanEndpoint),
                    Instant.now().plusSeconds(120),
                )
                val reconnected = try {
                    core2.connectionControl.connect(caller, confirmation)
                } finally {
                    core2.peers.clearTarget(caller, confirmation)
                }
                check(reconnected.getLongTermPeer() == windowsPeer)
                val snapshot2 = reconnected.getSnapshot()
                check(snapshot2.phase == ProtocolSessionPhase.Authenticated)
                check(core2.state.getSnapshot().admissions?.size == 1)
                trace(tag, "Phase 2 non-QR LAN entry=4 session authenticated over UDP")

                check(core2.peerConnections.closeIdleSession(snapshot2.binding.sessionId))
                check(core2.peerConnections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                check(File(workspace, "phase2-authenticated").createNewFile())

                // Phase 3: Windows revokes Android peer -> Android entry=4 reconnect over UDP is rejected.
                withTimeout(30_000) { while (!File(workspace, "phase3-revoked").exists()) delay(20) }
                val revokedConfirmation = core2.peers.confirmInvitationTarget(
                    caller,
                    windowsPeer,
                    ProtocolInvitationEndpoint(lan, lanEndpoint),
                    Instant.now().plusSeconds(120),
                )
                val remoteRejected = try {
                    runCatching {
                        withTimeout(3_000) { core2.connectionControl.connect(caller, revokedConfirmation) }
                    }.isFailure
                } finally {
                    core2.peers.clearTarget(caller, revokedConfirmation)
                }
                check(remoteRejected)
                check(core2.peerConnections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                trace(tag, "Phase 3 remote-revoked LAN entry=4 attempt rejected")

                // Local forgetPeer also rejects outgoing entry=4 before authentication.
                core2.peerConnections.forgetPeer(windowsPeer)
                val localConfirmation = core2.peers.confirmInvitationTarget(
                    caller,
                    windowsPeer,
                    ProtocolInvitationEndpoint(lan, lanEndpoint),
                    Instant.now().plusSeconds(120),
                )
                val localRejected = try {
                    runCatching {
                        withTimeout(2_000) { core2.connectionControl.connect(caller, localConfirmation) }
                    }.isFailure
                } finally {
                    core2.peers.clearTarget(caller, localConfirmation)
                }
                check(localRejected)
                check(core2.peerConnections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                trace(tag, "Phase 3 local-revoked LAN entry=4 attempt rejected")
                check(File(workspace, "phase3-done").createNewFile())
            } catch (error: Throwable) {
                phase2Failure = error
                Log.e(tag, "LAN durable reconnect test failed", error)
                throw error
            } finally {
                try {
                    withTimeout(20_000) { core2.shutdown() }
                    allReleased = true
                } catch (cleanup: Throwable) {
                    phase2Failure?.addSuppressed(cleanup) ?: throw cleanup
                }
            }
        } finally {
            if (allReleased) check(workspace.deleteRecursively())
        }
    }
}
