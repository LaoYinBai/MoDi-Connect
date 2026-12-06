package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.HostIdentityCrypto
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
import com.modi.connect.platform.admission.ProductProtocolAdmissionAuthority
import com.modi.connect.plugins.audio.AudioPlugin
import com.modi.connect.plugins.audio.IAudioPcmSource
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import com.modi.connect.state.*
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
import java.security.SecureRandom
import java.time.Instant
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.Cipher
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec
import kotlin.math.PI
import kotlin.math.sin

class CandidatePairingMultiPathAndAlternateUiTest {
    @Test fun sasAndPakeEntriesEnforceMutualConfirmationDomainOwnershipAndNoTransitiveTrustByDefault() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        assertEquals("[REDACTED]", PakeSecretCode.fromChars("987654".toCharArray()).toString())
        PakeSecretCode.fromChars("987654".toCharArray()).let { secret ->
            secret.close()
            assertTrue(runCatching { secret.useBytes { 0 } }.exceptionOrNull() is IllegalStateException)
        }

        val pakeVector = loadSyntheticPakeVector()
        PakeVerifierSecret.fromRecordBytes(pakeVector.verifier).let { verifier ->
            assertEquals("[REDACTED]", verifier.toString())
            verifier.close()
            assertTrue(runCatching { verifier.useRecordBytes { 0 } }.exceptionOrNull() is IllegalStateException)
        }

        for (delivery in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-sas-pake-").toFile()
            try {
                withTimeout(35_000) {
                    val provider = TransportProviderId.parse("transport.custom-fifth")
                    val clock = ControlledProtocolClock()
                    val hub = RoutedCandidateNetwork(provider, delivery, 1200)

                    val nodeA = FullCandidateNode.open(File(root, "node-a"), listOf(hub), clock)
                    val nodeB = FullCandidateNode.open(File(root, "node-b"), listOf(hub), clock)
                    val nodeC = FullCandidateNode.open(File(root, "node-c"), listOf(hub), clock)
                    var nodeD: FullCandidateNode? = null
                    var ownedNode: FullCandidateNode? = null

                    try {
                        val listeningB = launch { nodeB.connectionsUi.listen(provider) }
                        val listeningA = launch { nodeA.connectionsUi.listen(provider) }
                        hub.waitListening(nodeB.localPeer)
                        hub.waitListening(nodeA.localPeer)
                        try {
                            // 1. SAS Reject (CO04): aborts immediately with zero persisted trust.
                            val obsAToB1 = nodeA.observePeer(provider, nodeB.localPeer, "Node-B")
                            val rejectingConnect = async { runCatching { nodeA.pairingUi.connectSasObservation(obsAToB1, ProtocolAuthorizationMode.LongTerm) } }
                            waitUntil {
                                nodeA.pairingUi.getSnapshot().pendingSasPrompts.size == 1 &&
                                    nodeB.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                            }

                            val promptA = nodeA.pairingUi.getSnapshot().pendingSasPrompts.single()
                            val promptB = nodeB.pairingUi.getSnapshot().pendingSasPrompts.single()
                            assertEquals(promptA.verificationDigits, promptB.verificationDigits)
                            assertEquals(14, promptA.verificationDigits.length)
                            assertEquals(nodeB.localPeer, promptA.verifiedPeer)
                            assertEquals(nodeA.localPeer, promptB.verifiedPeer)

                            assertTrue(nodeB.pairingUi.rejectSas(promptB.promptId))
                            assertNotNull(rejectingConnect.await().exceptionOrNull())
                            assertTrue(nodeA.store.getSnapshot().admissions.orEmpty().isEmpty())
                            assertTrue(nodeB.store.getSnapshot().admissions.orEmpty().isEmpty())
                            assertTrue(nodeA.connectionsUi.getSessions().isEmpty())
                            assertTrue(nodeB.connectionsUi.getSessions().isEmpty())

                            // 2. SAS Mutual Confirm (CO04): establishes LongTerm 0.2.0 Session between A and B.
                            val obsAToB2 = nodeA.observePeer(provider, nodeB.localPeer, "Node-B")
                            val confirmingConnect = async { nodeA.pairingUi.connectSasObservation(obsAToB2, ProtocolAuthorizationMode.LongTerm) }
                            waitUntil {
                                nodeA.pairingUi.getSnapshot().pendingSasPrompts.size == 1 &&
                                    nodeB.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                            }

                            val confirmPromptA = nodeA.pairingUi.getSnapshot().pendingSasPrompts.single()
                            val confirmPromptB = nodeB.pairingUi.getSnapshot().pendingSasPrompts.single()
                            assertEquals(confirmPromptA.verificationDigits, confirmPromptB.verificationDigits)
                            assertTrue(nodeA.pairingUi.confirmSas(confirmPromptA.promptId))
                            assertTrue(nodeB.pairingUi.confirmSas(confirmPromptB.promptId))

                            val sasSnapA = confirmingConnect.await()
                            assertEquals(ProtocolSessionPhase.Authenticated, sasSnapA.phase)
                            waitUntil { nodeB.connectionsUi.getSessions().size == 1 }
                            assertTrue(nodeA.store.getSnapshot().admissions.orEmpty().any { it.confirmed && it.remotePeer == nodeB.localPeer.value })
                            assertTrue(nodeB.store.getSnapshot().admissions.orEmpty().any { it.confirmed && it.remotePeer == nodeA.localPeer.value })

                            assertTrue(nodeA.connectionsUi.closeIdleSession(sasSnapA.binding.sessionId))
                            waitUntil { nodeB.connectionsUi.getSessions().isEmpty() }

                            // 3. PAKE (CO05): B provisions PAKE verifier & 1-attempt LongTerm window; C connects to B.
                            PakeVerifierSecret.fromRecordBytes(pakeVector.verifier).use { verifier ->
                                nodeB.pairingUi.provisionPakeVerifier(pakeVector.parameters, verifier)
                            }
                            val window = nodeB.pairingUi.openPakeWindow(pakeVector.registrationId, ProtocolAuthorizationMode.LongTerm, 120, 1)
                            assertEquals(pakeVector.registrationId, window.registrationId)

                            // Mode mismatch (Temporary vs LongTerm window) is rejected!
                            val obsMismatch = nodeC.observePeer(provider, nodeB.localPeer, "Node-B")
                            PakeSecretCode.fromBytes(pakeVector.passwordBytes).use { mismatchCode ->
                                assertNotNull(runCatching {
                                    nodeC.pairingUi.connectPakeObservation(obsMismatch, pakeVector.parameters, mismatchCode, ProtocolAuthorizationMode.Temporary)
                                }.exceptionOrNull())
                            }

                            // Matching LongTerm PAKE succeeds and consumes the 1-attempt budget.
                            val obsCToB = nodeC.observePeer(provider, nodeB.localPeer, "Node-B")
                            val pakeSnapC = PakeSecretCode.fromBytes(pakeVector.passwordBytes).use { validCode ->
                                nodeC.pairingUi.connectPakeObservation(obsCToB, pakeVector.parameters, validCode, ProtocolAuthorizationMode.LongTerm)
                            }
                            assertEquals(ProtocolSessionPhase.Authenticated, pakeSnapC.phase)
                            waitUntil { nodeB.connectionsUi.getSessions().any { it.binding.expectedPeer == nodeC.localPeer } }
                            assertTrue(nodeC.store.getSnapshot().admissions.orEmpty().any { it.confirmed && it.remotePeer == nodeB.localPeer.value })

                            assertTrue(nodeC.connectionsUi.closeIdleSession(pakeSnapC.binding.sessionId))
                            waitUntil { nodeB.connectionsUi.getSessions().isEmpty() }

                            // Exhausted 1-attempt PAKE window rejects a replay/second attempt!
                            nodeD = FullCandidateNode.open(File(root, "node-d"), listOf(hub), clock)
                            val obsDToB = nodeD!!.observePeer(provider, nodeB.localPeer, "Node-B")
                            PakeSecretCode.fromBytes(pakeVector.passwordBytes).use { replayCode ->
                                assertNotNull(runCatching {
                                    nodeD!!.pairingUi.connectPakeObservation(obsDToB, pakeVector.parameters, replayCode, ProtocolAuthorizationMode.LongTerm)
                                }.exceptionOrNull())
                            }

                            // 4. NoTransitiveTrustByDefault (MP02-P15.2): A<->B and B<->C are confirmed LongTerm,
                            //    but C has ZERO transitive trust or recovery rights on A!
                            val obsCToA = nodeC.observePeer(provider, nodeA.localPeer, "Node-A")
                            assertNotNull(runCatching { nodeC.connectionsUi.connectObservation(obsCToA) }.exceptionOrNull())
                            assertTrue(nodeA.store.getSnapshot().admissions.orEmpty().none { it.remotePeer == nodeC.localPeer.value })

                            // 5. Already domain-owned device guard (MP02-P15.2): fixed PAKE code on an owned
                            //    (trustDomain != null) device NEVER opens LongTerm enrollment or grants admin!
                            ownedNode = FullCandidateNode.open(File(root, "owned-node"), listOf(hub), clock, initializeTrustDomain = true)
                            assertNotNull(ownedNode!!.store.getSnapshot().trustDomain)
                            assertTrue(ownedNode!!.trustDirectory.getSnapshot().recoverability.localIsDomainAdmin)

                            PakeVerifierSecret.fromRecordBytes(pakeVector.verifier).use { ownedVerifier ->
                                ownedNode!!.pairingUi.provisionPakeVerifier(pakeVector.parameters, ownedVerifier)
                            }
                            assertTrue(runCatching {
                                ownedNode!!.pairingUi.openPakeWindow(pakeVector.registrationId, ProtocolAuthorizationMode.LongTerm, 120, 2)
                            }.exceptionOrNull() is IllegalStateException)

                            val listeningOwned = launch { ownedNode!!.connectionsUi.listen(provider) }
                            hub.waitListening(ownedNode!!.localPeer)
                            try {
                                ownedNode!!.pairingUi.openPakeWindow(pakeVector.registrationId, ProtocolAuthorizationMode.Temporary, 120, 2)
                                val obsDToOwned = nodeD!!.observePeer(provider, ownedNode!!.localPeer, "Owned-Host")
                                val tempGuestSnap = PakeSecretCode.fromBytes(pakeVector.passwordBytes).use { guestCode ->
                                    nodeD!!.pairingUi.connectPakeObservation(obsDToOwned, pakeVector.parameters, guestCode, ProtocolAuthorizationMode.Temporary)
                                }
                                assertEquals(ProtocolSessionPhase.Authenticated, tempGuestSnap.phase)
                                assertTrue(ownedNode!!.store.getSnapshot().admissions.orEmpty().isEmpty())
                                assertTrue(nodeD!!.store.getSnapshot().admissions.orEmpty().isEmpty())
                                assertNull(nodeD!!.store.getSnapshot().trustDomain)
                                assertFalse(nodeD!!.trustDirectory.getSnapshot().recoverability.localIsDomainAdmin)
                                assertTrue(nodeD!!.connectionsUi.closeIdleSession(tempGuestSnap.binding.sessionId))
                                waitUntil { ownedNode!!.connectionsUi.getSessions().isEmpty() }
                            } finally {
                                listeningOwned.cancelAndJoin()
                            }
                        } finally {
                            listeningB.cancelAndJoin()
                            listeningA.cancelAndJoin()
                        }
                    } finally {
                        ownedNode?.close()
                        nodeD?.close()
                        nodeC.close()
                        nodeB.close()
                        nodeA.close()
                    }
                }
            } finally {
                root.deleteRecursively()
            }
        }
    }

    @Test fun temporaryWindowStartsAtFirstSuccessfulReconnectEnforcesAllFixed24hInvariants() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        val root = Files.createTempDirectory("modi-android-temp24h-").toFile()
        try {
            withTimeout(35_000) {
                val provider = TransportProviderId.parse("community.temp24h")
                val clock = ControlledProtocolClock()
                val hub = RoutedCandidateNetwork(provider, TransportDeliveryMode.Message, 1200)
                val leftDir = File(root, "left")
                val rightDir = File(root, "right")
                val leftProtection = createStaticProtection()
                val rightProtection = createStaticProtection()

                val rightPeer: PeerId = run {
                    val left = FullCandidateNode.open(leftDir, listOf(hub), clock, protection = leftProtection)
                    val right = FullCandidateNode.open(rightDir, listOf(hub), clock, protection = rightProtection)
                    val capturedPeer = right.localPeer
                    try {
                        left.installDuplexProbe()
                        right.installDuplexProbe()

                        val listening = launch { right.connectionsUi.listen(provider) }
                        hub.waitListening(capturedPeer)
                        try {
                            val invitation = right.pairingUi.createInvitationWithMode(listOf(provider), ProtocolAuthorizationMode.Temporary)
                            val initialSnap = try {
                                val parsed = left.connectionsUi.readInvitation(invitation.document.presentation)
                                assertEquals(ProtocolAuthorizationMode.Temporary, parsed.authorizationMode)
                                left.connectionsUi.connectInvitation(invitation.document.presentation, parsed.endpoints.single())
                            } finally {
                                invitation.close()
                            }

                            assertEquals(ProtocolSessionPhase.Authenticated, initialSnap.phase)
                            waitUntil { right.connectionsUi.getSessions().size == 1 }
                            assertTrue(left.store.getSnapshot().admissions.orEmpty().isEmpty())
                            assertTrue(right.store.getSnapshot().admissions.orEmpty().isEmpty())

                            // (a) Initial continuous session: advancing fake clock >25 hours does NOT start or expire a 24h window!
                            clock.advanceHours(25)
                            val tempSnapA = left.pairingUi.getSnapshot().temporaryAuthorizations.single()
                            assertTrue(tempSnapA.isActive)
                            assertFalse(tempSnapA.reconnectWindowStarted)
                            assertNull(tempSnapA.deadlineMonotonicUs)
                            assertNull(left.pairingUi.getSnapshot().sessionAuthorizations.single().temporaryDeadlineMonotonicUs)
                            assertEquals(ProtocolSessionPhase.Authenticated, left.connectionsUi.getSessions().single().phase)

                            assertTrue(left.connectionsUi.closeIdleSession(initialSnap.binding.sessionId))
                            waitUntil { right.connectionsUi.getSessions().isEmpty() }

                            // (b) Failed reconnect attempt does NOT start the 24h window!
                            hub.dropNextHandshakePacket = true
                            val obsFail = left.observePeer(provider, capturedPeer, "Right")
                            assertNotNull(runCatching { left.connectionsUi.connectObservation(obsFail) }.exceptionOrNull())
                            hub.dropNextHandshakePacket = false

                            val tempAfterFail = left.pairingUi.getSnapshot().temporaryAuthorizations.single()
                            assertTrue(tempAfterFail.isActive)
                            assertFalse(tempAfterFail.reconnectWindowStarted)
                            assertNull(tempAfterFail.deadlineMonotonicUs)

                            // (c) First successful reconnect (entry=4, mode=2) atomically stamps the fixed 24h deadline!
                            val beforeReconnectUs = clock.nowUs
                            val obsReconnect1 = left.observePeer(provider, capturedPeer, "Right")
                            val reconnectSnap1 = left.connectionsUi.connectObservation(obsReconnect1)
                            val afterReconnectUs = clock.nowUs
                            assertEquals(ProtocolSessionPhase.Authenticated, reconnectSnap1.phase)
                            waitUntil { right.connectionsUi.getSessions().size == 1 }

                            val stampedLeft = left.pairingUi.getSnapshot().temporaryAuthorizations.single()
                            val stampedRight = right.pairingUi.getSnapshot().temporaryAuthorizations.single()
                            assertTrue(stampedLeft.isActive)
                            assertTrue(stampedLeft.reconnectWindowStarted)
                            val fixedDeadlineLeft = checkNotNull(stampedLeft.deadlineMonotonicUs)
                            val fixedDeadlineRight = checkNotNull(stampedRight.deadlineMonotonicUs)
                            assertTrue(fixedDeadlineLeft in (beforeReconnectUs + TemporaryAuthorization.WindowUs)..(afterReconnectUs + TemporaryAuthorization.WindowUs))
                            assertEquals(fixedDeadlineLeft, left.pairingUi.getSnapshot().sessionAuthorizations.single().temporaryDeadlineMonotonicUs)

                            // (d) Advance +6 hours, run requestRekey, close & perform a 2nd reconnect: deadline NEVER extends!
                            clock.advanceHours(6)
                            left.sessions.getActiveSessionOwners().single().requestRekey()
                            delay(60)
                            assertEquals(fixedDeadlineLeft, left.pairingUi.getSnapshot().temporaryAuthorizations.single().deadlineMonotonicUs)

                            assertTrue(left.connectionsUi.closeIdleSession(reconnectSnap1.binding.sessionId))
                            waitUntil { right.connectionsUi.getSessions().isEmpty() }

                            clock.advanceHours(2)
                            val obsReconnect2 = left.observePeer(provider, capturedPeer, "Right")
                            val reconnectSnap2 = left.connectionsUi.connectObservation(obsReconnect2)
                            assertEquals(ProtocolSessionPhase.Authenticated, reconnectSnap2.phase)
                            waitUntil { right.connectionsUi.getSessions().size == 1 }

                            assertEquals(fixedDeadlineLeft, left.pairingUi.getSnapshot().temporaryAuthorizations.single().deadlineMonotonicUs)
                            assertEquals(fixedDeadlineRight, right.pairingUi.getSnapshot().temporaryAuthorizations.single().deadlineMonotonicUs)

                            waitUntil {
                                left.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" } &&
                                    right.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" }
                            }
                            val rightSessionSnap2 = right.connectionsUi.getSessions().single()
                            val leftBizReq = left.businessUi.prepare(DuplexProbePlugin.declaration.id, reconnectSnap2.binding.sessionId)
                            val rightBizReq = right.businessUi.prepare(DuplexProbePlugin.declaration.id, rightSessionSnap2.binding.sessionId)
                            coroutineScope {
                                val s1 = async { left.businessUi.start(leftBizReq) }
                                val s2 = async { right.businessUi.start(rightBizReq) }
                                s1.await(); s2.await()
                            }
                            val leftLane = checkNotNull(left.duplexProbe!!.lanes[leftBizReq.id])
                            val rightLane = checkNotNull(right.duplexProbe!!.lanes[rightBizReq.id])
                            val receivedBefore = async { rightLane.receiveMessages().first() }
                            leftLane.send("before-expiry".encodeToByteArray())
                            assertEquals("before-expiry", receivedBefore.await().payload.decodeToString())

                            // (e) Crossing the 24h deadline revokes/closes the active connected 0.2.0 Session and Channels!
                            val liveOwnerBeforeExpiry = left.sessions.getActiveSessionOwners().single()
                            clock.advanceTo(maxOf(fixedDeadlineLeft, fixedDeadlineRight) + 1_000_000L)
                            val immediatePhase = liveOwnerBeforeExpiry.getSnapshot().phase
                            assertTrue(immediatePhase in setOf(ProtocolSessionPhase.Revoked, ProtocolSessionPhase.Closing, ProtocolSessionPhase.Closed))

                            waitUntil {
                                left.connectionsUi.getSessions().isEmpty() &&
                                    right.connectionsUi.getSessions().isEmpty()
                            }
                            val expiredTemp = left.pairingUi.getSnapshot().temporaryAuthorizations.single()
                            assertFalse(expiredTemp.isActive)
                            assertEquals(0L, expiredTemp.remainingMicroseconds)
                            assertNotNull(runCatching { leftLane.send("after-expiry".encodeToByteArray()) }.exceptionOrNull())

                            val obsAfterExpiry = left.observePeer(provider, capturedPeer, "Right")
                            assertNotNull(runCatching { left.connectionsUi.connectObservation(obsAfterExpiry) }.exceptionOrNull())
                        } finally {
                            listening.cancelAndJoin()
                        }
                    } finally {
                        right.close()
                        left.close()
                    }
                    capturedPeer
                }

                // (f) Host shutdown & restart NEVER revives an expired or in-memory temporary authorization!
                val reopenedLeft = FullCandidateNode.open(leftDir, listOf(hub), clock, protection = leftProtection)
                val reopenedRight = FullCandidateNode.open(rightDir, listOf(hub), clock, protection = rightProtection)
                try {
                    assertTrue(reopenedLeft.pairingUi.getSnapshot().temporaryAuthorizations.isEmpty())
                    assertTrue(reopenedLeft.store.getSnapshot().admissions.orEmpty().isEmpty())
                    val listening = launch { reopenedRight.connectionsUi.listen(provider) }
                    hub.waitListening(rightPeer)
                    try {
                        val obsReopened = reopenedLeft.observePeer(provider, rightPeer, "Right")
                        assertNotNull(runCatching { reopenedLeft.connectionsUi.connectObservation(obsReopened) }.exceptionOrNull())
                    } finally {
                        listening.cancelAndJoin()
                    }
                } finally {
                    reopenedRight.close()
                    reopenedLeft.close()
                }
            }
        } finally {
            root.deleteRecursively()
        }
    }

    @Test fun onePhysicalReaderScopedSessionsAttachesVerifiedSecondPathSurvivesPrimaryDropAndRejectsUndersizedPaths() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        verifyMultiPathIoOutcomes()

        for (delivery in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-android-multipath-").toFile()
            try {
                withTimeout(35_000) {
                    val primaryProvider = TransportProviderId.parse("transport.primary-test")
                    val fifthProvider = TransportProviderId.parse("transport.custom-fifth")
                    val undersizedProvider = TransportProviderId.parse("transport.undersized-test")
                    val clock = ControlledProtocolClock()

                    val primaryHub = RoutedCandidateNetwork(primaryProvider, delivery, 1200)
                    val fifthHub = RoutedCandidateNetwork(fifthProvider, delivery, 1200)
                    val undersizedHub = RoutedCandidateNetwork(undersizedProvider, TransportDeliveryMode.Message, 200)

                    val left = FullCandidateNode.open(File(root, "left"), listOf(primaryHub, fifthHub, undersizedHub), clock)
                    val right = FullCandidateNode.open(File(root, "right"), listOf(primaryHub, fifthHub, undersizedHub), clock)
                    var failure: Throwable? = null
                    try {
                        left.installDuplexProbe()
                        right.installDuplexProbe()

                        val listeningPrimary = launch { right.connectionsUi.listen(primaryProvider) }
                        primaryHub.waitListening(right.localPeer)
                        try {
                            val invitation = right.connectionsUi.createInvitation(listOf(primaryProvider))
                            val leftSnap = try {
                                val parsed = left.connectionsUi.readInvitation(invitation.document.presentation)
                                left.connectionsUi.connectInvitation(invitation.document.presentation, parsed.endpoints.single())
                            } finally {
                                invitation.close()
                            }

                            assertEquals(ProtocolSessionPhase.Authenticated, leftSnap.phase)
                            assertEquals(1, leftSnap.activePaths.single().pathAlias)
                            assertEquals(primaryProvider, leftSnap.activePaths.single().providerId)

                            waitUntil {
                                right.connectionsUi.getSessions().size == 1 &&
                                    left.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" } &&
                                    right.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" }
                            }
                            val rightSnap = right.connectionsUi.getSessions().single()

                            val leftBiz = left.businessUi.prepare(DuplexProbePlugin.declaration.id, leftSnap.binding.sessionId)
                            val rightBiz = right.businessUi.prepare(DuplexProbePlugin.declaration.id, rightSnap.binding.sessionId)
                            coroutineScope {
                                val s1 = async { left.businessUi.start(leftBiz) }
                                val s2 = async { right.businessUi.start(rightBiz) }
                                s1.await(); s2.await()
                            }

                            val leftLane = checkNotNull(left.duplexProbe!!.lanes[leftBiz.id])
                            val rightLane = checkNotNull(right.duplexProbe!!.lanes[rightBiz.id])
                            val rxQueue = Channel<String>(Channel.UNLIMITED)
                            val txQueue = Channel<String>(Channel.UNLIMITED)
                            val rxCollector = launch { rightLane.receiveMessages().collect { rxQueue.send(it.payload.decodeToString()) } }
                            val txCollector = launch { leftLane.receiveMessages().collect { txQueue.send(it.payload.decodeToString()) } }

                            try {
                                leftLane.send("over-path-1".encodeToByteArray())
                                assertEquals("over-path-1", rxQueue.receive())

                                // Reject undersized (< 296 bytes) candidate path without harming Path 1!
                                val acceptingUndersized = async { runCatching { right.pairingUi.acceptSessionPath(rightSnap.binding.sessionId, undersizedProvider) } }
                                undersizedHub.waitListening(right.localPeer)
                                val obsUndersized = left.observePeer(undersizedProvider, right.localPeer, "Right-Undersized")
                                assertTrue(runCatching {
                                    left.pairingUi.attachSessionPath(leftSnap.binding.sessionId, obsUndersized)
                                }.exceptionOrNull() is IllegalArgumentException)
                                assertTrue(acceptingUndersized.await().exceptionOrNull() is IllegalArgumentException)
                                assertEquals(ProtocolSessionPhase.Authenticated, left.connectionsUi.getSessions().single().phase)

                                // Reject mismatched PeerId target!
                                val obsWrongPeer = left.observePeer(fifthProvider, PeerId.parse("e".repeat(64)), "Foreign")
                                assertTrue(runCatching {
                                    left.pairingUi.attachSessionPath(leftSnap.binding.sessionId, obsWrongPeer)
                                }.exceptionOrNull() is ServiceAccessException)

                                // Attach 2nd candidate path over 5th provider -> native reachability validation!
                                val acceptingFifth = async { right.pairingUi.acceptSessionPath(rightSnap.binding.sessionId, fifthProvider) }
                                fifthHub.waitListening(right.localPeer)
                                val obsFifth = left.observePeer(fifthProvider, right.localPeer, "Right-Fifth")

                                val verifiedLeftPath2 = left.pairingUi.attachSessionPath(leftSnap.binding.sessionId, obsFifth)
                                val verifiedRightPath2 = acceptingFifth.await()
                                assertEquals(2, verifiedLeftPath2.pathAlias)
                                assertEquals(fifthProvider, verifiedLeftPath2.providerId)
                                assertEquals(2, verifiedRightPath2.pathAlias)
                                assertEquals(fifthProvider, verifiedRightPath2.providerId)

                                waitUntil {
                                    left.connectionsUi.getSessions().single().activePaths.size == 2 &&
                                        right.connectionsUi.getSessions().single().activePaths.size == 2
                                }
                                assertTrue(primaryHub.connections().all { it.maxConcurrentReaders.get() <= 1 })
                                assertTrue(fifthHub.connections().all { it.maxConcurrentReaders.get() <= 1 })
                                assertEquals(2, left.sessionTopology.getSnapshot().sessions.single().connections.size)

                                // Drop Path 1 (primaryHub) -> Session + Duplex Channel SURVIVE seamlessly over Path 2!
                                assertTrue(left.store.getSnapshot().recoveries.isEmpty())
                                primaryHub.severAllActiveConnections()

                                waitUntil {
                                    val paths = left.connectionsUi.getSessions().single().activePaths
                                    paths.size == 1 && paths[0].pathAlias == 2 && paths[0].providerId == fifthProvider
                                }
                                val survivingSnap = left.connectionsUi.getSessions().single()
                                assertEquals(leftSnap.binding.sessionId, survivingSnap.binding.sessionId)
                                assertEquals(ProtocolSessionPhase.Authenticated, survivingSnap.phase)
                                assertTrue(left.store.getSnapshot().recoveries.isEmpty())

                                leftLane.send("over-path-2-forward".encodeToByteArray())
                                assertEquals("over-path-2-forward", rxQueue.receive())

                                rightLane.send("over-path-2-reply".encodeToByteArray())
                                assertEquals("over-path-2-reply", txQueue.receive())
                            } finally {
                                rxCollector.cancelAndJoin()
                                txCollector.cancelAndJoin()
                            }

                            left.businessUi.stop(leftBiz)
                            right.businessUi.stop(rightBiz)
                            assertTrue(left.connectionsUi.closeIdleSession(leftSnap.binding.sessionId))
                            waitUntil {
                                left.connectionsUi.getSessions().isEmpty() &&
                                    right.connectionsUi.getSessions().isEmpty()
                            }

                            // Closed session never resurrects on late attach attempt!
                            val obsLate = left.observePeer(fifthProvider, right.localPeer, "Right-Late")
                            assertTrue(runCatching {
                                left.pairingUi.attachSessionPath(leftSnap.binding.sessionId, obsLate)
                            }.exceptionOrNull() is ServiceAccessException)
                            assertTrue(left.connectionsUi.getSessions().isEmpty())
                        } finally {
                            listeningPrimary.cancelAndJoin()
                        }
                    } catch (error: Throwable) {
                        failure = error
                        throw error
                    } finally {
                        withContext(NonCancellable) {
                            var cleanupFailure: Throwable? = null
                            for (node in listOf(right, left)) {
                                try {
                                    node.close()
                                } catch (error: Throwable) {
                                    val earlier = failure ?: cleanupFailure
                                    if (earlier == null) cleanupFailure = error
                                    else if (earlier !== error) earlier.addSuppressed(error)
                                }
                            }
                            cleanupFailure?.let { throw it }
                        }
                    }
                }
            } finally {
                root.deleteRecursively()
            }
        }
    }

    @Test fun alternateUiNeedsNoOfficialPresentationUnmountingUiDoesNotStopBusinessAndNewProviderNeedsNoKernelOrAudioBranch() = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        for (contract in listOf(IPeerConnectionCommands::class.java, IPairingAdmissionCommands::class.java, IBusinessInstanceCommands::class.java, ITrustDomainDirectory::class.java, ITrustRecoveryCommands::class.java)) {
            for (method in contract.declaredMethods) {
                assertFalse(method.returnType.name.contains("com.modi.connect.state"))
                assertFalse(method.returnType.name.contains("com.modi.connect.protocoladapter"))
            }
        }

        val root = Files.createTempDirectory("modi-android-altui-fifth-").toFile()
        try {
            withTimeout(35_000) {
                val fifthProvider = TransportProviderId.parse("transport.custom-fifth")
                val sixthProvider = TransportProviderId.parse("transport.custom-sixth")
                val clock = ControlledProtocolClock()
                val fifthHub = RoutedCandidateNetwork(fifthProvider, TransportDeliveryMode.Message, 1200)
                val sixthHub = RoutedCandidateNetwork(sixthProvider, TransportDeliveryMode.ByteStream, 1200)

                // 1. Boot both nodes HEADLESS with ZERO official UI plugin loaded!
                val sender = FullCandidateNode.open(File(root, "sender"), listOf(fifthHub, sixthHub), clock, includeAudioSender = true)
                val receiver = FullCandidateNode.open(File(root, "receiver"), listOf(fifthHub, sixthHub), clock, includeAudioReceiver = true)
                try {
                    sender.installDuplexProbe()
                    receiver.installDuplexProbe()

                    assertTrue(sender.host.declarations.none { PluginRole.Ui in it.roles })
                    assertTrue(receiver.host.declarations.none { PluginRole.Ui in it.roles })

                    // 2. Mount MinimalAlternateUiPlugin using ONLY public SDK 0.1.29 contracts + borrowed UI commands!
                    val altUiId = PluginId.parse("community.ui.minimal-alternate")
                    var mountedUi: MinimalAlternateUiPlugin? = null
                    val altUiManifest = PluginManifest(
                        id = altUiId,
                        publisher = "community.test",
                        version = "0.1.0",
                        apiRange = "^0.1.29",
                        roles = listOf(PluginRole.Ui),
                        serviceDependencies = listOf(
                            ServiceDependency(CapabilityId.parse("peer.updates"), "^0.1.0"),
                            ServiceDependency(CapabilityId.parse("session.updates"), "^0.1.0"),
                            ServiceDependency(CapabilityId.parse("trust.directory"), "^0.1.0"),
                            ServiceDependency(CapabilityId.parse("trust.updates"), "^0.1.0"),
                        ),
                    )
                    sender.host.registerExternal(HostPluginDefinition(altUiManifest, {
                        MinimalAlternateUiPlugin(sender.connectionsUi, sender.pairingUi, sender.businessUi).also { mountedUi = it }
                    }))
                    sender.host.activateExternal(altUiId)
                    val ui = checkNotNull(mountedUi)
                    assertEquals(TrustProfileHealthState.Uninitialized, ui.readTrustView().health)

                    val listening = launch { receiver.connectionsUi.listen(fifthProvider) }
                    fifthHub.waitListening(receiver.localPeer)
                    try {
                        // 3. Alternate UI drives Temporary mode selection + SAS pairing over 5th custom provider!
                        ui.pairing.setSelectedMode(ProtocolAuthorizationMode.Temporary)
                        assertEquals(ProtocolAuthorizationMode.Temporary, ui.pairing.getSnapshot().selectedMode)

                        val obsFifth = sender.observePeer(fifthProvider, receiver.localPeer, "Receiver-Fifth")
                        val connectingSas = async { ui.pairing.connectSasObservation(obsFifth, ProtocolAuthorizationMode.Temporary) }
                        waitUntil {
                            ui.pairing.getSnapshot().pendingSasPrompts.size == 1 &&
                                receiver.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                        }
                        val senderPrompt = ui.pairing.getSnapshot().pendingSasPrompts.single()
                        val receiverPrompt = receiver.pairingUi.getSnapshot().pendingSasPrompts.single()
                        assertEquals(senderPrompt.verificationDigits, receiverPrompt.verificationDigits)
                        ui.pairing.confirmSas(senderPrompt.promptId)
                        receiver.pairingUi.confirmSas(receiverPrompt.promptId)

                        val sessionSnap = connectingSas.await()
                        assertEquals(ProtocolSessionPhase.Authenticated, sessionSnap.phase)
                        waitUntil { receiver.connectionsUi.getSessions().size == 1 }
                        val receiverSessionSnap = receiver.connectionsUi.getSessions().single()

                        assertTrue(ui.pairing.getSnapshot().temporaryAuthorizations.any { it.peerId == receiver.localPeer && it.isActive })
                        assertEquals(TrustProfileHealthState.Uninitialized, ui.readTrustView().health)

                        // Attach 2nd path over 6th custom provider and correlate snapshots!
                        val acceptingSixth = async { receiver.pairingUi.acceptSessionPath(receiverSessionSnap.binding.sessionId, sixthProvider) }
                        sixthHub.waitListening(receiver.localPeer)
                        val obsSixth = sender.observePeer(sixthProvider, receiver.localPeer, "Receiver-Sixth")
                        val attachedPath = ui.pairing.attachSessionPath(sessionSnap.binding.sessionId, obsSixth)
                        acceptingSixth.await()
                        assertEquals(2, attachedPath.pathAlias)

                        waitUntil {
                            ui.pairing.getSnapshot().sessionAuthorizations.any {
                                it.sessionId == sessionSnap.binding.sessionId && it.activePaths.size == 2
                            } && ui.latestSessionDirectory?.sessions?.isEmpty() == true
                        }

                        // 4. Start BOTH Duplex business + real AudioPlugin streaming over 5th/6th custom providers!
                        waitUntil {
                            ui.connections.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" } &&
                                ui.connections.getSessions().single().peerCapabilities.any { it.capabilityId.value == "business.audio.receive" } &&
                                receiver.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "business.audio.send" }
                        }

                        val senderDuplexReq = ui.business.prepare(DuplexProbePlugin.declaration.id, sessionSnap.binding.sessionId)
                        val receiverDuplexReq = receiver.businessUi.prepare(DuplexProbePlugin.declaration.id, receiverSessionSnap.binding.sessionId)
                        coroutineScope {
                            val s1 = async { ui.business.start(senderDuplexReq) }
                            val s2 = async { receiver.businessUi.start(receiverDuplexReq) }
                            s1.await(); s2.await()
                        }

                        val receiverAudioReq = receiver.businessUi.prepare(OpusReceiverProbePlugin.declaration.id, receiverSessionSnap.binding.sessionId)
                        val senderAudioReq = ui.business.prepare(AudioPlugin.declaration.id, sessionSnap.binding.sessionId)
                        coroutineScope {
                            val rStart = async { receiver.businessUi.start(receiverAudioReq) }
                            val sStart = async { ui.business.start(senderAudioReq) }
                            rStart.await(); sStart.await()
                        }

                        sender.pcmPlatform!!.emitSineFrames(senderAudioReq.id, 18)
                        waitUntil { receiver.opusReceiver!!.receivedPackets.get() >= 6 }

                        // 5. UnmountingUiDoesNotStopBusiness: deactivate/unmount Alternate UI plugin!
                        sender.host.deactivateExternal(altUiId)
                        assertTrue(ui.released)
                        assertTrue(sender.host.snapshots.none { it.id == altUiId && it.state == PluginRuntimeState.Initialized })

                        assertEquals(ProtocolSessionPhase.Authenticated, sender.connectionsUi.getSessions().single().phase)
                        val senderLane = checkNotNull(sender.duplexProbe!!.lanes[senderDuplexReq.id])
                        val receiverLane = checkNotNull(receiver.duplexProbe!!.lanes[receiverDuplexReq.id])
                        val nextMsg = async { receiverLane.receiveMessages().first() }
                        senderLane.send("headless-after-ui-unmount".encodeToByteArray())
                        assertEquals("headless-after-ui-unmount", nextMsg.await().payload.decodeToString())

                        val packetsBefore = receiver.opusReceiver!!.receivedPackets.get()
                        sender.pcmPlatform!!.emitSineFrames(senderAudioReq.id, 12)
                        waitUntil { receiver.opusReceiver!!.receivedPackets.get() > packetsBefore }

                        // NC2-P12.3: Audio drop/stop/restart on multi-path (5th -> 6th) preserves shared Session & Duplex flow!
                        fifthHub.severAllActiveConnections()
                        waitUntil {
                            val senderPaths = sender.connectionsUi.getSessions().single().activePaths
                            val receiverPaths = receiver.connectionsUi.getSessions().single().activePaths
                            senderPaths.size == 1 && senderPaths[0].providerId == sixthProvider &&
                                receiverPaths.size == 1 && receiverPaths[0].providerId == sixthProvider
                        }
                        sender.businessUi.stop(senderAudioReq)
                        receiver.businessUi.stop(receiverAudioReq)

                        val rxStopMsg = async(start = CoroutineStart.UNDISPATCHED) { receiverLane.receiveMessages().first() }
                        senderLane.send("duplex-survives-audio-stop".encodeToByteArray())
                        assertEquals("duplex-survives-audio-stop", rxStopMsg.await().payload.decodeToString())

                        val receiverAudioReq2 = receiver.businessUi.prepare(OpusReceiverProbePlugin.declaration.id, receiverSessionSnap.binding.sessionId)
                        val senderAudioReq2 = sender.businessUi.prepare(AudioPlugin.declaration.id, sessionSnap.binding.sessionId)
                        coroutineScope {
                            val rStart = async { receiver.businessUi.start(receiverAudioReq2) }
                            val sStart = async { sender.businessUi.start(senderAudioReq2) }
                            rStart.await(); sStart.await()
                        }
                        val packetsBefore2 = receiver.opusReceiver!!.receivedPackets.get()
                        sender.pcmPlatform!!.emitSineFrames(senderAudioReq2.id, 14)
                        waitUntil { receiver.opusReceiver!!.receivedPackets.get() > packetsBefore2 }

                        val rxRestartMsg = async(start = CoroutineStart.UNDISPATCHED) { receiverLane.receiveMessages().first() }
                        senderLane.send("duplex-survives-audio-restart".encodeToByteArray())
                        assertEquals("duplex-survives-audio-restart", rxRestartMsg.await().payload.decodeToString())
                        assertEquals(sessionSnap.binding.sessionId, sender.connectionsUi.getSessions().single().binding.sessionId)

                        sender.businessUi.stop(senderAudioReq2)
                        receiver.businessUi.stop(receiverAudioReq2)
                        sender.businessUi.stop(senderDuplexReq)
                        receiver.businessUi.stop(receiverDuplexReq)
                        assertTrue(sender.connectionsUi.closeIdleSession(sessionSnap.binding.sessionId))
                    } finally {
                        listening.cancelAndJoin()
                    }
                } finally {
                    receiver.close()
                    sender.close()
                }
            }
        } finally {
            root.deleteRecursively()
        }
    }

    @Test fun activeDisconnectRevokesTemporaryAuthorizationWithoutBlockingFreshPairingAndPreservesLongTermReconnect(): Unit = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        val root = Files.createTempDirectory("modi-android-disconnect-").toFile()
        try {
            withTimeout(35_000) {
                val provider = TransportProviderId.parse("transport.lan-test")
                val clock = ControlledProtocolClock()
                val hub = RoutedCandidateNetwork(provider, TransportDeliveryMode.ByteStream, 1200)

                val left = FullCandidateNode.open(File(root, "left"), listOf(hub), clock)
                val right = FullCandidateNode.open(File(root, "right"), listOf(hub), clock)
                try {
                    val listening = launch { right.connectionsUi.listen(provider) }
                    hub.waitListening(right.localPeer)
                    try {
                        // 1. Pair in Temporary mode via SAS, actively disconnect -> revokes TemporaryAuthorization without blocking fresh pairing.
                        val obsTemp = left.observePeer(provider, right.localPeer, "Right-Temp")
                        val connectingTemp = async { left.pairingUi.connectSasObservation(obsTemp, ProtocolAuthorizationMode.Temporary) }
                        waitUntil {
                            left.pairingUi.getSnapshot().pendingSasPrompts.size == 1 &&
                                right.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                        }
                        left.pairingUi.confirmSas(left.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        right.pairingUi.confirmSas(right.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        val tempSnap = connectingTemp.await()

                        assertTrue(left.pairingUi.getSnapshot().temporaryAuthorizations.any { it.peerId == right.localPeer && it.isActive })
                        assertTrue(left.pairingUi.disconnectSession(tempSnap.binding.sessionId))

                        waitUntil { left.connectionsUi.getSessions().isEmpty() && right.connectionsUi.getSessions().isEmpty() }
                        assertTrue(left.pairingUi.getSnapshot().temporaryAuthorizations.none { it.peerId == right.localPeer && it.isActive })
                        assertTrue(left.peers.getSnapshot().peers.none { it.id == right.localPeer && it.trust == PeerTrustState.Revoked })

                        val obsDenied = left.observePeer(provider, right.localPeer, "Right-Denied")
                        assertNotNull(runCatching { left.connectionsUi.connectObservation(obsDenied) }.exceptionOrNull())

                        val obsFresh = left.observePeer(provider, right.localPeer, "Right-Fresh")
                        val connectingFresh = async { left.pairingUi.connectSasObservation(obsFresh, ProtocolAuthorizationMode.Temporary) }
                        waitUntil {
                            left.pairingUi.getSnapshot().pendingSasPrompts.size == 1 &&
                                right.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                        }
                        left.pairingUi.confirmSas(left.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        right.pairingUi.confirmSas(right.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        val freshSnap = connectingFresh.await()
                        assertEquals(ProtocolSessionPhase.Authenticated, freshSnap.phase)
                        assertTrue(left.pairingUi.disconnectSession(freshSnap.binding.sessionId))
                        waitUntil { left.connectionsUi.getSessions().isEmpty() && right.connectionsUi.getSessions().isEmpty() }

                        // 2. Pair in LongTerm mode via SAS, actively disconnect -> closes Session while preserving LongTerm reconnect.
                        val obsLong = left.observePeer(provider, right.localPeer, "Right-Long")
                        val connectingLong = async { left.pairingUi.connectSasObservation(obsLong, ProtocolAuthorizationMode.LongTerm) }
                        waitUntil {
                            left.pairingUi.getSnapshot().pendingSasPrompts.size == 1 &&
                                right.pairingUi.getSnapshot().pendingSasPrompts.size == 1
                        }
                        left.pairingUi.confirmSas(left.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        right.pairingUi.confirmSas(right.pairingUi.getSnapshot().pendingSasPrompts.single().promptId)
                        val longSnap = connectingLong.await()

                        assertTrue(left.pairingUi.disconnectSession(longSnap.binding.sessionId))
                        waitUntil { left.connectionsUi.getSessions().isEmpty() && right.connectionsUi.getSessions().isEmpty() }

                        val obsReconnect = left.observePeer(provider, right.localPeer, "Right-Reconnect")
                        val reconnected = left.connectionsUi.connectObservation(obsReconnect)
                        assertEquals(ProtocolSessionPhase.Authenticated, reconnected.phase)
                        assertTrue(left.pairingUi.disconnectSession(reconnected.binding.sessionId))
                    } finally {
                        listening.cancelAndJoin()
                    }
                } finally {
                    right.close()
                    left.close()
                }
            }
        } finally {
            root.deleteRecursively()
        }
    }

    @Test fun channelProviderPolicyAllowsAuthorizedSubsetAndRejectsUnauthorizedOrUndersizedProvider(): Unit = runBlocking {
        assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")

        val root = Files.createTempDirectory("modi-android-channel-policy-").toFile()
        try {
            withTimeout(35_000) {
                val primaryProvider = TransportProviderId.parse("transport.primary-test")
                val fifthProvider = TransportProviderId.parse("transport.custom-fifth")
                val undersizedProvider = TransportProviderId.parse("transport.undersized-test")
                val missingProvider = TransportProviderId.parse("transport.unregistered")
                val clock = ControlledProtocolClock()

                val primaryHub = RoutedCandidateNetwork(primaryProvider, TransportDeliveryMode.ByteStream, 1200)
                val fifthHub = RoutedCandidateNetwork(fifthProvider, TransportDeliveryMode.ByteStream, 1200)
                val undersizedHub = RoutedCandidateNetwork(undersizedProvider, TransportDeliveryMode.Message, 200)

                val left = FullCandidateNode.open(File(root, "left"), listOf(primaryHub, fifthHub, undersizedHub), clock)
                val right = FullCandidateNode.open(File(root, "right"), listOf(primaryHub, fifthHub, undersizedHub), clock)
                try {
                    val undersizedProbe = ProviderScopedChannelProbePlugin("candidate.probe.undersized", listOf(undersizedProvider))
                    val missingProbe = ProviderScopedChannelProbePlugin("candidate.probe.missing", listOf(missingProvider))
                    val fifthLeftProbe = ProviderScopedChannelProbePlugin("candidate.probe.fifth", listOf(fifthProvider))
                    val fifthRightProbe = ProviderScopedChannelProbePlugin("candidate.probe.fifth", listOf(fifthProvider))

                    val capSvcL = DuplexCapabilityServicePlugin()
                    val capSvcR = DuplexCapabilityServicePlugin()
                    left.host.registerExternal(HostPluginDefinition(DuplexCapabilityServicePlugin.declaration, { capSvcL }))
                    right.host.registerExternal(HostPluginDefinition(DuplexCapabilityServicePlugin.declaration, { capSvcR }))
                    left.host.activateExternal(DuplexCapabilityServicePlugin.declaration.id)
                    right.host.activateExternal(DuplexCapabilityServicePlugin.declaration.id)

                    listOf(undersizedProbe, missingProbe, fifthLeftProbe).forEach { p ->
                        left.host.registerExternal(HostPluginDefinition(p.declaration, { p }))
                        left.host.activateExternal(p.declaration.id)
                    }
                    right.host.registerExternal(HostPluginDefinition(fifthRightProbe.declaration, { fifthRightProbe }))
                    right.host.activateExternal(fifthRightProbe.declaration.id)

                    val listening = launch { right.connectionsUi.listen(primaryProvider) }
                    primaryHub.waitListening(right.localPeer)
                    try {
                        val invitation = right.connectionsUi.createInvitation(listOf(primaryProvider))
                        val leftSnap = try {
                            val parsed = left.connectionsUi.readInvitation(invitation.document.presentation)
                            left.connectionsUi.connectInvitation(invitation.document.presentation, parsed.endpoints.single())
                        } finally {
                            invitation.close()
                        }

                        waitUntil {
                            right.connectionsUi.getSessions().size == 1 &&
                                left.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" } &&
                                right.connectionsUi.getSessions().single().peerCapabilities.any { it.capabilityId.value == "sample.peer" }
                        }
                        val rightSnap = right.connectionsUi.getSessions().single()

                        val acceptingFifth = async { right.pairingUi.acceptSessionPath(rightSnap.binding.sessionId, fifthProvider) }
                        fifthHub.waitListening(right.localPeer)
                        val obsFifth = left.observePeer(fifthProvider, right.localPeer, "Right-Fifth")
                        left.pairingUi.attachSessionPath(leftSnap.binding.sessionId, obsFifth)
                        acceptingFifth.await()

                        // 1. Undersized (<296B) and unregistered providers are rejected with Unauthorized!
                        val badSizeReq = left.businessUi.prepare(undersizedProbe.declaration.id, leftSnap.binding.sessionId)
                        val errSize = runCatching { left.businessUi.start(badSizeReq) }.exceptionOrNull() as? ServiceAccessException
                        assertEquals(PluginFailureCode.Unauthorized, errSize?.code)

                        val missingReq = left.businessUi.prepare(missingProbe.declaration.id, leftSnap.binding.sessionId)
                        val errMissing = runCatching { left.businessUi.start(missingReq) }.exceptionOrNull() as? ServiceAccessException
                        assertEquals(PluginFailureCode.Unauthorized, errMissing?.code)

                        // 2. Host-authorized subset [fifthProvider] succeeds and survives primaryHub drop!
                        val okLeftReq = left.businessUi.prepare(fifthLeftProbe.declaration.id, leftSnap.binding.sessionId)
                        val okRightReq = right.businessUi.prepare(fifthRightProbe.declaration.id, rightSnap.binding.sessionId)
                        coroutineScope {
                            val s1 = async { left.businessUi.start(okLeftReq) }
                            val s2 = async { right.businessUi.start(okRightReq) }
                            s1.await(); s2.await()
                        }

                        primaryHub.severAllActiveConnections()
                        waitUntil {
                            val paths = left.connectionsUi.getSessions().single().activePaths
                            paths.size == 1 && paths[0].providerId == fifthProvider
                        }

                        val leftLane = checkNotNull(fifthLeftProbe.lanes[okLeftReq.id])
                        val rightLane = checkNotNull(fifthRightProbe.lanes[okRightReq.id])
                        val rxMsg = async(start = CoroutineStart.UNDISPATCHED) { rightLane.receiveMessages().first() }
                        leftLane.send("scoped-fifth-ok".encodeToByteArray())
                        assertEquals("scoped-fifth-ok", rxMsg.await().payload.decodeToString())

                        // 3. Drop remaining active path -> zero-path teardown finishes without 30s hang!
                        fifthHub.severAllActiveConnections()
                        left.businessUi.stop(okLeftReq)
                        right.businessUi.stop(okRightReq)
                    } finally {
                        listening.cancelAndJoin()
                    }
                } finally {
                    right.close()
                    left.close()
                }
            }
        } finally {
            root.deleteRecursively()
        }
    }

    private suspend fun verifyMultiPathIoOutcomes() {
        val instance = ByteArray(16) { 0x42 }
        var mode = 0
        val io1 = ProtocolHostIo(instance, 1, 10, { TransportSendReceipt(it.size) }, {})
        val io2 = ProtocolHostIo(instance, 2, 20, { payload ->
            when (mode) {
                0 -> TransportSendReceipt(payload.size)
                1 -> TransportSendReceipt(payload.size - 1)
                2 -> throw CancellationException("canceled")
                else -> throw IOException("simulated send error")
            }
        }, {})

        fun buildSendOutput(inst: ByteArray, gen: Long, opId: Long, alias: Int, data: ByteArray): ByteArray =
            ByteBuffer.allocate(56 + data.size).order(ByteOrder.LITTLE_ENDIAN)
                .putShort(1).putShort(1).putLong(0).put(inst).putInt(24 + data.size)
                .putLong(opId).putInt(alias).putLong(gen).putInt(data.size).put(data).array()

        for (testMode in 0..3) {
            mode = testMode
            val sendOut = buildSendOutput(instance, 20L, 100L + testMode, 2, byteArrayOf(1, 2, 3, 4))
            assertTrue(runCatching { io1.complete(sendOut) }.exceptionOrNull() is IOException)
            val receipt = io2.complete(sendOut)
            val view = ByteBuffer.wrap(receipt).order(ByteOrder.LITTLE_ENDIAN)
            assertEquals(11, view.getShort(2).toInt())
            val expectedOutcome = when (testMode) { 0 -> 0; 1 -> 1; 2 -> 2; else -> 1 }
            assertEquals(expectedOutcome, receipt[48].toInt())
        }
    }

    private suspend fun waitUntil(predicate: () -> Boolean) {
        while (!predicate()) delay(15)
    }

    private data class SyntheticPakeVector(
        val registrationId: String,
        val parameters: ByteArray,
        val verifier: ByteArray,
        val passwordBytes: ByteArray,
    )

    private fun decodeHex(hex: String): ByteArray =
        ByteArray(hex.length / 2) { idx -> hex.substring(idx * 2, idx * 2 + 2).toInt(16).toByte() }

    private fun loadSyntheticPakeVector(): SyntheticPakeVector {
        val paramsHex = checkNotNull(System.getProperty("modi.protocol.candidate.parametersHex"))
        val verifierHex = checkNotNull(System.getProperty("modi.protocol.candidate.verifierHex"))
        val passwordHex = checkNotNull(System.getProperty("modi.protocol.candidate.passwordHex"))
        return SyntheticPakeVector(
            registrationId = paramsHex.substring(0, 32).lowercase(),
            parameters = decodeHex(paramsHex),
            verifier = decodeHex(verifierHex),
            passwordBytes = decodeHex(passwordHex),
        )
    }

    private fun createStaticProtection(): Pair<(ByteArray) -> ByteArray, (ByteArray) -> ByteArray> {
        val raw = ByteArray(32).also(SecureRandom()::nextBytes)
        val key: SecretKey = SecretKeySpec(raw, "AES")
        raw.fill(0)
        val protect: (ByteArray) -> ByteArray = { plain ->
            val iv = ByteArray(12).also(SecureRandom()::nextBytes)
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, iv))
            iv + c.doFinal(plain)
        }
        val unprotect: (ByteArray) -> ByteArray = { wrapped ->
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, wrapped.copyOfRange(0, 12)))
            c.doFinal(wrapped.copyOfRange(12, wrapped.size))
        }
        return protect to unprotect
    }

    private class ControlledProtocolClock {
        private val startNanos = System.nanoTime()
        private val offsetUs = AtomicLong(1_000_000L)
        private val epochSec = Instant.now().epochSecond

        val nowUs: Long get() = offsetUs.get() + maxOf(0L, (System.nanoTime() - startNanos) / 1_000L)
        val wallNow: Instant get() = Instant.ofEpochSecond(epochSec + (nowUs / 1_000_000L))

        fun advanceHours(hours: Int) {
            offsetUs.addAndGet(hours * 3600L * 1_000_000L)
        }

        fun advanceTo(targetUs: Long) {
            while (true) {
                val cur = nowUs
                if (cur >= targetUs) return
                offsetUs.addAndGet(targetUs - cur)
            }
        }
    }

    private class RoutedCandidateNetwork(
        provider: TransportProviderId,
        mode: TransportDeliveryMode,
        maxSendBytes: Int,
    ) {
        private val gate = Any()
        private val listeners = LinkedHashMap<PeerId, RoutedPeerTransport>()
        private val allConnections = mutableListOf<SingleReaderPipeConnection>()

        val descriptor = TransportProviderDescriptor(provider, mode, maxSendBytes)
        @Volatile var dropNextHandshakePacket = false

        fun connections(): List<SingleReaderPipeConnection> = synchronized(gate) { allConnections.toList() }

        fun register(peer: PeerId, transport: RoutedPeerTransport?) = synchronized(gate) {
            if (transport == null) listeners.remove(peer) else listeners[peer] = transport
        }

        suspend fun waitListening(peer: PeerId) {
            while (true) {
                val ready = synchronized(gate) { listeners[peer]?.isListening == true }
                if (ready) return
                delay(10)
            }
        }

        suspend fun connectTo(endpoint: TransportEndpoint): ITransportConnection {
            val raw = endpoint.value
            val idx = raw.indexOf("peer:")
            if (idx < 0) throw IOException("Invalid routed endpoint $raw")
            val targetPeer = PeerId.parse(raw.substring(idx + 5))
            val target = synchronized(gate) { listeners[targetPeer] }
            if (target == null || !target.isListening) throw IOException("Target peer is not listening")

            val drop = dropNextHandshakePacket
            if (drop) dropNextHandshakePacket = false

            val client = SingleReaderPipeConnection(descriptor, dropOutgoingAfterFirst = drop)
            val server = SingleReaderPipeConnection(descriptor, dropOutgoingAfterFirst = false)
            client.other = server
            server.other = client
            synchronized(gate) {
                allConnections.add(client)
                allConnections.add(server)
            }
            target.enqueueIncoming(server)
            return client
        }

        suspend fun severAllActiveConnections() {
            val active = synchronized(gate) { allConnections.toList() }
            active.forEach { it.close() }
        }
    }

    private class RoutedPeerTransport(
        private val network: RoutedCandidateNetwork,
        private val localPeer: PeerId,
    ) : IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportPreparation {
        private var incoming: Channel<ITransportConnection>? = null
        @Volatile var isListening = false

        val declaration = PluginManifest(
            PluginId.parse("transport.routed.${network.descriptor.id.value.replace('.', '-')}.${localPeer.value.take(8)}"),
            "community.test",
            "0.1.0",
            "*",
            roles = listOf(PluginRole.Transport),
        )

        override val descriptor: TransportProviderDescriptor get() = network.descriptor
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() {
            isListening = false
            network.register(localPeer, null)
            incoming?.close()
        }

        override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> =
            listOf(TransportEndpoint.parse("routed://${network.descriptor.id.value}/peer:${localPeer.value}"))

        override suspend fun connect(request: TransportConnectRequest): ITransportConnection =
            network.connectTo(request.endpoint)

        suspend fun enqueueIncoming(server: ITransportConnection) {
            checkNotNull(incoming).send(server)
        }

        override fun accept(): Flow<ITransportConnection> = flow {
            val ch = Channel<ITransportConnection>(Channel.UNLIMITED)
            incoming = ch
            isListening = true
            network.register(localPeer, this@RoutedPeerTransport)
            try {
                for (conn in ch) emit(conn)
            } finally {
                isListening = false
                network.register(localPeer, null)
            }
        }
    }

    private class SingleReaderPipeConnection(
        override val descriptor: TransportProviderDescriptor,
        private val dropOutgoingAfterFirst: Boolean,
    ) : ITransportConnection {
        private val inbound = Channel<ByteArray>(Channel.UNLIMITED)
        private val activeReaders = AtomicInteger(0)
        private val sentPackets = AtomicInteger(0)
        @Volatile private var currentState = TransportConnectionState.Connected

        val maxConcurrentReaders = AtomicInteger(0)
        lateinit var other: SingleReaderPipeConnection
        override val id: ConnectionId = ConnectionId.new()
        override val state: TransportConnectionState get() = currentState

        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            if (currentState != TransportConnectionState.Connected) throw IOException("Connection closed")
            if (dropOutgoingAfterFirst && sentPackets.incrementAndGet() >= 1) {
                close()
                throw IOException("Simulated handshake drop")
            }
            val copy = payload.copyOf()
            if (descriptor.deliveryMode == TransportDeliveryMode.ByteStream && copy.size > 13) {
                other.inbound.send(copy.copyOfRange(0, 13))
                other.inbound.send(copy.copyOfRange(13, copy.size))
            } else {
                other.inbound.send(copy)
            }
            return TransportSendReceipt(copy.size)
        }

        override fun receive(): Flow<ByteArray> = flow {
            val nowReaders = activeReaders.incrementAndGet()
            while (true) {
                val prev = maxConcurrentReaders.get()
                if (nowReaders <= prev || maxConcurrentReaders.compareAndSet(prev, nowReaders)) break
            }
            if (nowReaders > 1) {
                activeReaders.decrementAndGet()
                throw IllegalStateException("Physical stream violated single-reader ownership!")
            }
            try {
                for (item in inbound) emit(item)
            } finally {
                activeReaders.decrementAndGet()
            }
        }

        override suspend fun close() {
            currentState = TransportConnectionState.Closed
            inbound.close()
            if (::other.isInitialized) other.inbound.close()
        }
    }

    private class ProviderScopedChannelProbePlugin(
        pluginId: String,
        private val allowedProviders: List<TransportProviderId>,
    ) : IPlugin, IBusinessPlugin {
        val declaration = PluginManifest(
            PluginId.parse(pluginId),
            "community.test",
            "0.1.0",
            "*",
            roles = listOf(PluginRole.Business),
            providedCapabilities = listOf(CapabilityId.parse("sample.peer")),
            remoteRequirements = listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.peer"), "^0.1.0")),
            serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")),
        )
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
                val l = f.service.openMessages(ChannelId.parse("sample/scoped"), CapabilityId.parse("sample.peer"), ChannelFlowDirection.Duplex, allowedProviders)
                lane = l
                lanes[context.request.id] = l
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

    private class DuplexProbePlugin : IPlugin, IBusinessPlugin {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.duplex.probe"),
                "community.test",
                "0.1.0",
                "*",
                roles = listOf(PluginRole.Business),
                providedCapabilities = listOf(CapabilityId.parse("sample.peer")),
                remoteRequirements = listOf(RemoteCapabilityRequirement(CapabilityId.parse("sample.peer"), "^0.1.0")),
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
                lane?.release()
                factory?.release()
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class DuplexCapabilityServicePlugin : IPlugin, IServicePlugin, IBusinessCapability {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.duplex.capability"),
                "community.test",
                "0.1.0",
                "*",
                roles = listOf(PluginRole.CoreService),
                providedServices = listOf(ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0")),
            )
        }
        override fun getContract(): ProvidedService = ProvidedService(CapabilityId.parse("sample.peer"), "0.1.0")
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(CapabilityId.parse("sample.peer"), IBusinessCapability::class.java) { this }
        }
    }

    private class SyntheticPcmPlatform : IPlugin, IServicePlugin {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.audio.pcm-source"),
                "community.test",
                "0.1.0",
                "*",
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
            var src = sources[id]
            while (src == null) { delay(10); src = sources[id] }
            var phase = 0.0
            val step = 2.0 * PI * 440.0 / 48_000.0
            repeat(count) {
                val buf = ByteBuffer.allocate(1920).order(ByteOrder.LITTLE_ENDIAN)
                repeat(960) { buf.putShort((sin(phase) * 12_000.0).toInt().toShort()); phase += step }
                src.pcm.send(buf.array())
                delay(8)
            }
        }
    }

    private class OpusReceiverProbePlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability {
        companion object {
            private val receiveCap = CapabilityId.parse("business.audio.receive")
            val declaration = PluginManifest(
                PluginId.parse("candidate.audio.opus-receiver"),
                "community.test",
                "0.1.0",
                "*",
                roles = listOf(PluginRole.Business, PluginRole.CoreService),
                providedCapabilities = listOf(receiveCap),
                providedServices = listOf(ProvidedService(receiveCap, "0.1.0")),
                remoteRequirements = listOf(RemoteCapabilityRequirement(CapabilityId.parse("business.audio.send"), "^0.1.0")),
                serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")),
            )
        }
        val receivedPackets = AtomicInteger(0)
        override fun getContract(): ProvidedService = ProvidedService(receiveCap, "0.1.0")
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun registerServices(publisher: IServicePublisher) {
            publisher.publish(receiveCap, IBusinessCapability::class.java) { this }
        }
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            private var factory: IServiceLease<IChannelFactory>? = null
            private var lane: IChannelLease? = null
            private var worker: IOwnedWork? = null
            override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope, context.request.generation, BusinessInstanceState.Created)
                private set
            override suspend fun start() {
                val f = context.services.acquire(BusinessChannelServicesPlugin.factoryCapability, IChannelFactory::class.java)
                factory = f
                val l = f.service.open(ChannelId.parse("audio/primary"), receiveCap, ChannelFlowDirection.ReceiveOnly)
                lane = l
                worker = context.resources.launch {
                    coroutineScope {
                        launch {
                            l.watchPeerProperties().collect { props ->
                                props.values.singleOrNull { it.name == "audio.route" }?.let { route ->
                                    l.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route-ack", route.value))))
                                }
                            }
                        }
                        l.receive().collect { payload ->
                            if (payload.isNotEmpty()) receivedPackets.incrementAndGet()
                        }
                    }
                }
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            }
            override suspend fun stop() {
                worker?.requestCancel()
                runCatching { worker?.awaitCompletion() }
                lane?.release()
                factory?.release()
                snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
            }
        }
    }

    private class MinimalAlternateUiPlugin(
        val connections: IPeerConnectionCommands,
        val pairing: IPairingAdmissionCommands,
        val business: IBusinessInstanceCommands,
    ) : IPlugin, IPeerSnapshotObserver, ISessionSnapshotObserver, ITrustSnapshotObserver {
        private var peerUpdates: IServiceLease<IPeerUpdates>? = null
        private var sessionUpdates: IServiceLease<ISessionUpdates>? = null
        private var trustDir: IServiceLease<ITrustDomainDirectory>? = null
        private var trustUpdates: IServiceLease<ITrustUpdates>? = null
        @Volatile var latestSessionDirectory: SessionDirectorySnapshot? = null
        val observedTrustSnapshots = AtomicInteger(0)
        @Volatile var released = false

        override suspend fun initialize(context: IPluginContext) {
            peerUpdates = context.services.acquire(CapabilityId.parse("peer.updates"), IPeerUpdates::class.java)
            sessionUpdates = context.services.acquire(CapabilityId.parse("session.updates"), ISessionUpdates::class.java)
            trustDir = context.services.acquire(CapabilityId.parse("trust.directory"), ITrustDomainDirectory::class.java)
            trustUpdates = context.services.acquire(CapabilityId.parse("trust.updates"), ITrustUpdates::class.java)
            peerUpdates!!.service.subscribe(this)
            sessionUpdates!!.service.subscribe(this)
            trustUpdates!!.service.subscribe(this)
        }

        fun readTrustView(): TrustDomainViewSnapshot = trustDir!!.service.getSnapshot()
        override fun onSnapshot(snapshot: PeerDirectorySnapshot) = Unit
        override fun onSnapshot(snapshot: SessionDirectorySnapshot) { latestSessionDirectory = snapshot }
        override fun onSnapshot(snapshot: TrustDomainViewSnapshot) { observedTrustSnapshots.incrementAndGet() }

        override suspend fun release() {
            released = true
            trustUpdates?.release()
            trustDir?.release()
            sessionUpdates?.release()
            peerUpdates?.release()
        }
    }

    private class PublicBusinessBridge(
        private val host: () -> PluginRuntimeHost,
        private val sessions: SessionDirectoryPlugin,
        private val channels: BusinessChannelServicesPlugin,
    ) : IPlugin, IBusinessInstanceCommands {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("candidate.business-instances"), "modi.core", "0.1.0", "^0.1.29",
                roles = listOf(PluginRole.CoreService),
                packageDependencies = listOf(
                    PackageDependency(SessionDirectoryPlugin.declaration.id, "*"),
                    PackageDependency(BusinessChannelServicesPlugin.declaration.id, "*"),
                ),
            )
        }
        private class Entry(val controller: BusinessInstanceController, val child: IChildResourceScope)
        private val entries = ConcurrentHashMap<BusinessInstanceId, Entry>()
        private val history = ConcurrentHashMap<BusinessInstanceId, BusinessInstanceSnapshot>()
        private lateinit var resources: IResourceScope

        override suspend fun initialize(context: IPluginContext) { resources = context.resources }
        override suspend fun release() { entries.keys.toList().forEach { id -> entries.remove(id)?.let { stopEntry(id, it) } } }
        override fun getSnapshots(): List<BusinessInstanceSnapshot> = entries.values.map { it.controller.snapshot } + history.values

        override suspend fun prepare(pluginId: PluginId, sessionId: SessionId?): BusinessInstanceRequest {
            val root = host()
            val identity = root.snapshots.singleOrNull { it.id == pluginId && it.state == PluginRuntimeState.Initialized }
                ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
            val decl = root.declarations.single { it.id == pluginId }
            val session = sessionId?.let { sessions.findAuthenticatedSession(it) }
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

    private class FullCandidatePeerBridge(
        private val peers: PeerDirectory,
        private val transports: TransportRuntime,
        private val sessions: SessionDirectoryPlugin,
        private val dispatcher: ConfirmedConnectionDispatcher,
        private val authority: ProductProtocolAdmissionAuthority,
        private val localPeer: PeerId,
    ) : IPlugin, IPeerConnectionCommands, IPairingAdmissionCommands {
        companion object {
            val declaration = PluginManifest(
                PluginId.parse("core.client-connections"), "modi.core", "0.1.0", "^0.1.29",
                roles = listOf(PluginRole.CoreService),
                packageDependencies = listOf(
                    PackageDependency(ConfirmedConnectionDispatcher.declaration.id, "*"),
                    PackageDependency(PeerDirectoryPlugin.declaration.id, "*"),
                ),
            )
        }
        private var caller: PluginInstanceId? = null
        private fun callerId(): PluginInstanceId = checkNotNull(caller)
        override suspend fun initialize(context: IPluginContext) { caller = context.instanceId }
        override suspend fun release() = Unit

        override fun getPeers(): PeerDirectorySnapshot = peers.getSnapshot()
        override fun getProviders(): List<TransportProviderDescriptor> = transports.getProviders()
        override fun getSessions(): List<ProtocolSessionSnapshot> = sessions.getProtocolSessions()

        override fun getSnapshot(): PairingAdmissionSnapshot {
            val projections = sessions.getActiveSessionOwners().map { o ->
                val s = o.getSnapshot()
                SessionAuthorizationProjectionSnapshot(
                    s.binding.sessionId, s.binding.expectedPeer, s.phase,
                    o.getAuthorizationMode(), o.getTemporaryDeadlineMonotonicUs(), s.activePaths,
                )
            }
            return authority.captureSnapshot(projections)
        }

        override fun setSelectedMode(mode: ProtocolAuthorizationMode) = authority.setSelectedMode(mode)
        override suspend fun closeIdleSession(session: SessionId): Boolean = sessions.closeIdleSession(session)
        override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget = dispatcher.readInvitation(callerId(), presentation)

        override suspend fun connectObservation(observation: UUID): ProtocolSessionSnapshot {
            val conf = peers.confirmTarget(callerId(), observation)
            return try {
                val s = dispatcher.connect(callerId(), conf)
                s.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
                s.getSnapshot()
            } finally { peers.clearTarget(callerId(), conf) }
        }

        override suspend fun connectSasObservation(observation: UUID, mode: ProtocolAuthorizationMode): ProtocolSessionSnapshot {
            val conf = peers.confirmTarget(callerId(), observation)
            return try {
                val s = dispatcher.connectSas(callerId(), conf, mode)
                s.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
                s.getSnapshot()
            } finally { peers.clearTarget(callerId(), conf) }
        }

        override suspend fun confirmSas(promptId: UUID): Boolean = authority.respondSas(promptId, accept = true)
        override suspend fun rejectSas(promptId: UUID): Boolean = authority.respondSas(promptId, accept = false)
        override fun provisionPakeVerifier(parameters: ByteArray, verifierRecord: PakeVerifierSecret) =
            authority.provisionPakeVerifier(parameters, verifierRecord)
        override fun openPakeWindow(registrationId: String, allowedMode: ProtocolAuthorizationMode, durationSeconds: Int, maxAttempts: Int): PakeVerificationWindowSnapshot =
            authority.openPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts)

        override suspend fun connectPakeObservation(observation: UUID, parameters: ByteArray, code: PakeSecretCode, mode: ProtocolAuthorizationMode): ProtocolSessionSnapshot {
            val conf = peers.confirmTarget(callerId(), observation)
            return try {
                val s = dispatcher.connectPake(callerId(), conf, parameters, code, mode)
                s.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
                s.getSnapshot()
            } finally { peers.clearTarget(callerId(), conf) }
        }

        override suspend fun attachSessionPath(session: SessionId, observation: UUID): ProtocolVerifiedPathSnapshot {
            val conf = peers.confirmTarget(callerId(), observation)
            return try { dispatcher.attachSessionPath(callerId(), session, conf) } finally { peers.clearTarget(callerId(), conf) }
        }

        override suspend fun acceptSessionPath(session: SessionId, provider: TransportProviderId): ProtocolVerifiedPathSnapshot =
            dispatcher.acceptSessionPath(callerId(), session, provider)

        override suspend fun detachSessionPath(session: SessionId, connectionId: ConnectionId): Boolean =
            dispatcher.detachSessionPath(callerId(), session, connectionId)

        override suspend fun disconnectSession(session: SessionId): Boolean {
            val owner = sessions.getActiveSessionOwners()
                .firstOrNull { it.getSnapshot().binding.sessionId == session }
            owner?.getSnapshot()?.binding?.expectedPeer?.let { authority.revokeTemporaryPeer(it) }
            return sessions.closeSession(session)
        }

        override suspend fun connectInvitation(presentation: String, selected: ProtocolInvitationEndpoint): ProtocolSessionSnapshot {
            val conf = dispatcher.confirmInvitation(callerId(), presentation, selected)
            return try {
                val s = dispatcher.connectInvitation(callerId(), conf, presentation)
                s.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
                s.getSnapshot()
            } finally { peers.clearTarget(callerId(), conf) }
        }

        override suspend fun createInvitation(providers: List<TransportProviderId>): IPeerInvitationLease =
            createInvitationWithMode(providers, ProtocolAuthorizationMode.LongTerm)

        override suspend fun createInvitationWithMode(providers: List<TransportProviderId>, mode: ProtocolAuthorizationMode): IPeerInvitationLease {
            val issued = dispatcher.prepareInvitation(callerId(), localPeer, providers, mode)
            return object : IPeerInvitationLease {
                override val document: ProtocolInvitationDocument get() = issued.document
                override suspend fun close() = issued.release()
            }
        }

        override suspend fun listen(provider: TransportProviderId) = dispatcher.listen(callerId(), provider) { s ->
            s.getLongTermPeer()?.let { peers.rememberPeer(it, null) }
        }

        override suspend fun forgetPeer(peer: PeerId) {
            authority.revokeTemporaryPeer(peer)
            peers.revokePeer(peer)
        }
    }

    private class FullCandidateNode private constructor(
        val store: NextCoreStateStore,
        identity: ProtectedLocalIdentity,
        networks: List<RoutedCandidateNetwork>,
        clock: ControlledProtocolClock,
        protection: Pair<(ByteArray) -> ByteArray, (ByteArray) -> ByteArray>,
        includeAudioSender: Boolean,
        includeAudioReceiver: Boolean,
    ) {
        private val sources = LinkedHashMap<TransportProviderId, PeerDirectory.Source>()
        private val obsSeq = AtomicLong(0L)
        val localPeer = PeerId.parse(store.getSnapshot().localPeer)
        val peers = PeerDirectory(StatePeerMemoryStore(store))
        val sessionTopology = SessionRegistry(localPeer)
        val sessionDirectoryView: ISessionDirectory = sessionTopology.createView(PluginInstanceId.new())
        val authority = ProductProtocolAdmissionAuthority(
            store, identity, clock::nowUs, clock::wallNow, protection.first, protection.second,
        )
        lateinit var host: PluginRuntimeHost
        val transports = TransportRuntime { host.isCurrentPlugin(it) }
        val protocol = ApprovedProtocolPlugin(localPeer, authority, clock::nowUs, clock::wallNow, transports::getProviders)
        val pool = ConnectionLeasePool(sessionTopology)
        val sessions = SessionDirectoryPlugin(
            sessionTopology,
            pool,
            protocol,
            { host.snapshots.single { it.id == ApprovedProtocolPlugin.declaration.id }.instanceId },
            { },
            { session, scope -> session.publishLocalCapabilities(host::getPublishedCapabilities, scope) },
        )
        val dispatcher = ConfirmedConnectionDispatcher(
            peers, transports, pool, sessions, protocol,
            confirmInvitation = peers::confirmInvitationTarget,
        ) { host.isCurrentPlugin(it) }
        val channels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, { owner, purpose, snap ->
            val identitySnap = host.snapshots.singleOrNull { it.instanceId == owner && it.state == PluginRuntimeState.Initialized }
                ?: return@BusinessChannelServicesPlugin false
            val decl = host.declarations.single { it.id == identitySnap.id }
            purpose in decl.providedCapabilities && decl.remoteRequirements.filterNotNull().all { req ->
                snap.peerCapabilities.count { c -> c.capabilityId == req.capabilityId && PluginVersionRange.matches(req.contractRange, c.contractVersion) } == 1
            }
        }, transports::getProviders)
        val businessUi: IBusinessInstanceCommands = PublicBusinessBridge({ host }, sessions, channels)
        val bridge = FullCandidatePeerBridge(peers, transports, sessions, dispatcher, authority, localPeer)
        val connectionsUi: IPeerConnectionCommands = bridge
        val pairingUi: IPairingAdmissionCommands = bridge
        val trust = TrustDomainService(
            store = store,
            protocolSessions = sessions::getProtocolSessions,
            sessionTopology = sessionTopology::getSnapshot,
            peerDirectory = peers::getSnapshot,
            derivePublicKey = HostIdentityCrypto::publicKey,
            signWithSeed = HostIdentityCrypto::sign,
        )
        val trustDirectory: ITrustDomainDirectory = trust.createDirectoryView()
        var duplexProbe: DuplexProbePlugin? = null
        val pcmPlatform: SyntheticPcmPlatform? = if (includeAudioSender) SyntheticPcmPlatform() else null
        val audioPlugin: AudioPlugin? = if (includeAudioSender) AudioPlugin() else null
        val opusReceiver: OpusReceiverProbePlugin? = if (includeAudioReceiver) OpusReceiverProbePlugin() else null

        init {
            val defs = mutableListOf(
                HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
                HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(peers) }),
                HostPluginDefinition(TransportRuntime.declaration, { transports }),
            )
            for (net in networks) {
                val transport = RoutedPeerTransport(net, localPeer)
                defs.add(HostPluginDefinition(transport.declaration, { transport },
                    attachNative = { p, res -> transports.attach(transport.declaration, p, res) }))
            }
            defs.addAll(listOf(
                HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
                HostPluginDefinition(TrustCorePlugin.declaration, { TrustCorePlugin(trust) }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { dispatcher }),
                HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { channels }),
                HostPluginDefinition(PublicBusinessBridge.declaration, { businessUi as PublicBusinessBridge }),
                HostPluginDefinition(FullCandidatePeerBridge.declaration, { bridge }),
            ))
            if (includeAudioSender) {
                defs.add(HostPluginDefinition(SyntheticPcmPlatform.declaration, { pcmPlatform!! }))
                defs.add(HostPluginDefinition(AudioPlugin.declaration, { audioPlugin!! }))
            }
            if (includeAudioReceiver) {
                defs.add(HostPluginDefinition(OpusReceiverProbePlugin.declaration, { opusReceiver!! }))
            }
            host = PluginRuntimeHost(defs)
        }

        suspend fun installDuplexProbe() {
            val capSvc = DuplexCapabilityServicePlugin()
            val probe = DuplexProbePlugin()
            duplexProbe = probe
            host.registerExternal(HostPluginDefinition(DuplexCapabilityServicePlugin.declaration, { capSvc }))
            host.activateExternal(DuplexCapabilityServicePlugin.declaration.id)
            host.registerExternal(HostPluginDefinition(DuplexProbePlugin.declaration, { probe }))
            host.activateExternal(DuplexProbePlugin.declaration.id)
        }

        fun observePeer(provider: TransportProviderId, targetPeer: PeerId, displayName: String): UUID {
            val src = sources.getOrPut(provider) { peers.openSource(provider) }
            val seq = obsSeq.incrementAndGet()
            val ep = TransportEndpoint.parse("routed://${provider.value}/peer:${targetPeer.value}")
            src.observe("${targetPeer.value.take(12)}-$seq", seq, ep, displayName, targetPeer)
            return peers.getSnapshot().observations.last { it.provider == provider && it.endpoint == ep }.id
        }

        suspend fun close() {
            sources.values.forEach { it.close() }
            host.shutdown()
            store.close()
        }

        companion object {
            suspend fun open(
                profileDir: File,
                networks: List<RoutedCandidateNetwork>,
                clock: ControlledProtocolClock,
                initializeTrustDomain: Boolean = false,
                protection: Pair<(ByteArray) -> ByteArray, (ByteArray) -> ByteArray>? = null,
                includeAudioSender: Boolean = false,
                includeAudioReceiver: Boolean = false,
            ): FullCandidateNode {
                profileDir.mkdirs()
                val prot = protection ?: Pair(
                    { plain: ByteArray -> byteArrayOf(1) + plain },
                    { wrapped: ByteArray -> wrapped.copyOfRange(1, wrapped.size) },
                )
                val identity = ProtectedLocalIdentity(profileDir, prot.first, prot.second, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
                val trustRoot = if (initializeTrustDomain) {
                    ProtectedLocalIdentity(profileDir, prot.first, prot.second, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign, trustDomainRoot = true)
                } else null
                val store = NextCoreStateStore.openBound(profileDir, identity, HostIdentityCrypto::initialPeerId, trustRoot)
                if (initializeTrustDomain && store.getSnapshot().trustDomain == null) {
                    store.createFirstTrustDomain()
                }
                return FullCandidateNode(store, identity, networks, clock, prot, includeAudioSender, includeAudioReceiver).also {
                    it.host.initialize()
                }
            }
        }
    }
}
