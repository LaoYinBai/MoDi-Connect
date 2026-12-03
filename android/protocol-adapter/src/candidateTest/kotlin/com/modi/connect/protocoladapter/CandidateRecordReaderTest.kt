package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import cn.modiconnect.protocol.HostIdentityCrypto
import com.modi.connect.core.transports.TransportDeliveryMode
import com.modi.connect.core.transports.TransportSendReceipt
import com.modi.connect.core.transports.TransportProviderDescriptor
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.*
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.ITransportConnection
import com.modi.connect.core.transports.TransportConnectionState
import com.modi.connect.runtime.OwnedResourceScope
import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionDirectoryPlugin
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.ProtectedLocalIdentity
import com.modi.connect.state.QrInvitationUse
import com.modi.connect.state.StoredAdmission
import com.modi.connect.state.TrustBackupAvailability
import com.modi.connect.state.TrustImportDisposition
import com.modi.connect.state.TemporaryAuthorization
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.util.HexFormat
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketTimeoutException
import java.io.File
import java.io.IOException
import java.nio.file.Files
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.spec.GCMParameterSpec

class CandidateRecordReaderTest {
    private fun packet(capacity: Int, write: ByteBuffer.() -> Unit): ByteArray =
        ByteBuffer.allocate(capacity).order(ByteOrder.LITTLE_ENDIAN).apply(write).let { it.array().copyOf(it.position()) }

    private fun ByteBuffer.blob(text: String) {
        val bytes = text.encodeToByteArray()
        putShort(bytes.size.toShort()).put(bytes)
    }

    private fun vector(name: String): ByteArray =
        HexFormat.of().parseHex(checkNotNull(System.getProperty("modi.protocol.candidate.$name")))

    @Test fun candidateIssuesAndPreviewsInvitationForOwnedIdentity() = runBlocking {
        val peer = vector("identityInitialPeerHex")
        val publicKey = vector("identityPublicHex")
        val local = peer.toProtocolPeerId()
        val plugin = ApprovedProtocolPlugin(local) { publicKey }
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin })))
        host.initialize()
        try {
            val carrier = vector("dynamicInvitationHex")
            peer.copyInto(carrier, 1)
            publicKey.copyInto(carrier, 37)
            val expires = java.time.Instant.now().epochSecond + 120
            ByteBuffer.wrap(carrier).order(ByteOrder.LITTLE_ENDIAN).putLong(117, expires)
            fun presentation() = "modi://pair/1/" + java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(carrier)
            if (ApprovedProtocolMetadata.version == "0.2.0-alpha.1") {
                val scope = OwnedResourceScope()
                try {
                    val endpoint = ProtocolInvitationEndpoint(TransportProviderId.parse("transport.usb"),
                        TransportEndpoint.parse("adb://fixture/tcp/12348"))
                    val expiry = java.time.Instant.ofEpochSecond(expires)
                    val issued = plugin.createInvitation(local, listOf(endpoint), expiry, scope)
                    val issuedTarget = plugin.readInvitation(issued.presentation)
                    assertEquals(local, issuedTarget.expectedPeer)
                    assertEquals(endpoint, issuedTarget.endpoints.single())
                    assertEquals(issued.expiresAt, issuedTarget.expiresAt)
                    assertTrue(runCatching {
                        plugin.createInvitation(PeerId.parse("foreign"), listOf(endpoint), expiry, scope)
                    }.exceptionOrNull() is IllegalArgumentException)
                } finally { scope.stop() }
                val target = plugin.readInvitation(presentation())
                assertEquals(HexFormat.of().formatHex(peer), target.expectedPeer.value)
                assertEquals("local-sample", target.endpoints.single().endpoint.value)
                assertEquals(expires, target.expiresAt.epochSecond)
                carrier[1] = (carrier[1].toInt() xor 1).toByte()
                assertTrue(runCatching { plugin.readInvitation(presentation()) }.exceptionOrNull() is IllegalArgumentException)
            } else {
                assertTrue(runCatching { plugin.readInvitation(presentation()) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
            }
        } finally { host.shutdown() }
    }

    @Test fun twoNativeCandidatesUseHostSignaturesWithoutImplicitAdmission() = runBlocking {
        handshake(accept = false)
    }

    @Test fun nativeReadyRequiresEvaluationAndTheExactCommitOnBothHosts() = runBlocking {
        val loopback = InetAddress.getLoopbackAddress()
        DatagramSocket(0, loopback).use { left ->
            DatagramSocket(0, loopback).use { right ->
                left.connect(loopback, right.localPort)
                right.connect(loopback, left.localPort)
                left.soTimeout = 50
                right.soTimeout = 50
                handshake(accept = true, sockets = left to right)
            }
        }
    }

    @Test fun nativeReadyAndScopedChannelUseFragmentedByteStream() = runBlocking {
        handshake(accept = true, delivery = TransportDeliveryMode.ByteStream)
    }

    @Test fun temporaryNativeAdmissionDoesNotExposeALongTermPeer() = runBlocking {
        handshake(accept = true, temporary = true)
    }

    @Test fun issuedInvitationIsRemovedByDurableUseExpiryOrScopeClose() = runBlocking {
        val publicKey = HostIdentityCrypto.publicKey(ByteArray(32))
        val peer = PeerId.parse(HexFormat.of().formatHex(HostIdentityCrypto.initialPeerId(publicKey)))
        var now = java.time.Instant.ofEpochSecond(1900)
        val issuer = ProtocolInvitationIssuer(peer, { publicKey }, { now })
        val scope = OwnedResourceScope()
        val endpoint = ProtocolInvitationEndpoint(TransportProviderId.parse("community.test"), TransportEndpoint.parse("fixture:qr"))
        fun issue(): String {
            val issued = issuer.issue(listOf(endpoint), now.plusSeconds(15), scope)
            val preview = ProtocolSession.inspectInvitationPresentation(issued.presentation, now.epochSecond, 600)
            assertEquals(peer.value, HexFormat.of().formatHex(preview.targetPeer()))
            return HexFormat.of().formatHex(preview.invitationId())
        }

        val id = issue()
        val request = ProtocolHostPairingRequest(1, PeerId.parse("fixture.peer"), id, "attempt", "binding", 10)
        assertNotNull(issuer.borrowMaterial(id))
        assertFalse(issuer.consume(request) { _, _, _ -> false })
        assertNotNull(issuer.borrowMaterial(id))
        assertTrue(issuer.consume(request) { _, expiry, acceptedAt -> expiry == 1915L && acceptedAt == 1900L })
        assertNull(issuer.borrowMaterial(id))
        assertFalse(issuer.consume(request) { _, _, _ -> error("Repeated consumption") })

        val expired = issue()
        now = now.plusSeconds(15)
        assertNull(issuer.borrowMaterial(expired))
        val revoked = issue()
        scope.stop()
        assertNull(issuer.borrowMaterial(revoked))
    }

    @Test fun nativeQrUsesTheDurableConsumeOwnerAndNoSasConfirmation() = runBlocking {
        handshake(accept = true, qr = true)
    }

    @Test fun nativePakePrechargesAndUsesTheProtectedRegisteredVerifier() = runBlocking {
        handshake(accept = true, pake = true)
    }

    @Test fun nativeTemporaryRecoveryStartsTheWindowAndExpiresAnActiveSession() = runBlocking {
        handshake(accept = true, temporary = true, recover = true)
    }

    @Test fun nativeSessionLosesAdmissionWhenItsDurablePeerIsRevoked() = runBlocking {
        handshake(accept = true, revokeLocal = true)
    }

    @Test fun protectedConfigurationBackupChecksKeyBytesAndCurrentDomainBeforePreview() {
        val test = Files.createTempDirectory("modi-config-backup-").toFile()
        try {
            val sourceDirectory = File(test, "source")
            val sourceIdentity = protectedIdentity(sourceDirectory)
            val sourceRoot = protectedIdentity(sourceDirectory, trustDomainRoot = true)
            fun openSource() = NextCoreStateStore.openBound(sourceDirectory, sourceIdentity,
                HostIdentityCrypto::initialPeerId, sourceRoot, HostIdentityCrypto::verify)
            fun open(name: String): NextCoreStateStore {
                val dir = File(test, name)
                return NextCoreStateStore.openBound(dir, protectedIdentity(dir), HostIdentityCrypto::initialPeerId,
                    protectedIdentity(dir, trustDomainRoot = true), HostIdentityCrypto::verify)
            }
            openSource().use { source -> open("other").use { other ->
                val domain = source.createFirstTrustDomain()
                other.createFirstTrustDomain()
                val before = source.getSnapshot()
                val key = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
                val backup = source.sealTrustConfigurationBackup(key)
                assertFalse(backup.contentEquals(source.sealTrustConfigurationBackup(key)))
                val opened = source.openTrustConfigurationBackup(backup, key)
                assertEquals(domain, opened.domain)
                assertEquals(before.revision, opened.sourceRevision)
                assertEquals(TrustImportDisposition.PendingVerification, source.previewTrustConfiguration(opened).disposition)
                assertThrows(IOException::class.java) { other.openTrustConfigurationBackup(backup, key) }
                val wrongKey = key.copyOf().also { it[0] = (it[0].toInt() xor 1).toByte() }
                assertThrows(java.security.GeneralSecurityException::class.java) { source.openTrustConfigurationBackup(backup, wrongKey) }
                val tampered = backup.copyOf().also { it[it.lastIndex] = (it.last().toInt() xor 1).toByte() }
                assertThrows(java.security.GeneralSecurityException::class.java) { source.openTrustConfigurationBackup(tampered, key) }
                assertThrows(IOException::class.java) { source.openTrustConfigurationBackup(backup.copyOf(backup.size - 1), key) }
                assertEquals(before.revision, source.getSnapshot().revision)

                val staged = source.stageTrustConfigurationImport(backup, key)
                assertThrows(IllegalStateException::class.java) { other.commitTrustConfigurationImport(staged) }
                assertEquals(before.revision, source.getSnapshot().revision)
                val receipt = source.commitTrustConfigurationImport(staged)
                assertEquals(before.revision, receipt.sourceRevision)
                assertTrue(source.getSnapshot().admissions!!.isEmpty())
                assertThrows(IllegalStateException::class.java) { source.commitTrustConfigurationImport(staged) }
                assertThrows(IllegalStateException::class.java) { source.stageTrustConfigurationImport(backup, key) }

                val newer = source.sealTrustConfigurationBackup(key)
                val interrupted = source.stageTrustConfigurationImport(newer, key)
                val path = File(test, "source/nextcore2/state.json")
                val staging = File(path.path + ".new")
                val committed = path.readBytes()
                staging.writeText("interrupted test staging")
                assertThrows(IOException::class.java) { source.commitTrustConfigurationImport(interrupted) }
                assertTrue(committed.contentEquals(path.readBytes()))
                source.close()
                openSource().use { reopened ->
                    assertEquals(receipt.sourceRevision, reopened.getSnapshot().pendingTrustImport!!.sourceRevision)
                    assertFalse(staging.exists())
                    assertTrue(reopened.getSnapshot().admissions!!.isEmpty())
                }
            } }
        } finally { check(test.deleteRecursively()) }
    }

    @Test fun recoveryKeyRegistrationIsSeparateRevocableAndNeverClonesTheDevice() {
        val profile = Files.createTempDirectory("modi-recovery-key-").toFile()
        val seed = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
        try {
            val device = protectedIdentity(profile)
            val root = protectedIdentity(profile, trustDomainRoot = true)
            fun open() = NextCoreStateStore.openBound(profile, device, HostIdentityCrypto::initialPeerId, root, HostIdentityCrypto::verify)
            val key = HostIdentityCrypto.publicKey(seed)
            val originalPeer = open().use { owner ->
                assertThrows(IllegalStateException::class.java) { owner.getRecoveryKeyRegistrationMessage(key) }
                owner.createFirstTrustDomain()
                assertThrows(IllegalArgumentException::class.java) { owner.getRecoveryKeyRegistrationMessage(device.readPublicKey()) }
                assertThrows(IllegalArgumentException::class.java) { owner.getRecoveryKeyRegistrationMessage(root.readPublicKey()) }
                val proof = HostIdentityCrypto.sign(seed, owner.getRecoveryKeyRegistrationMessage(key))
                val invalid = proof.copyOf().also { it[it.lastIndex] = (it.last().toInt() xor 1).toByte() }
                assertThrows(IllegalStateException::class.java) { owner.registerRecoveryKey(key, invalid) }
                assertEquals(1L, owner.registerRecoveryKey(key, proof).revision)
                assertThrows(IllegalStateException::class.java) { owner.registerRecoveryKey(key, proof) }
                val backupKey = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
                val backup = owner.sealRecoveryKeyBackup(backupKey, seed, HostIdentityCrypto::publicKey)
                val wrongSeed = seed.copyOf().apply { this[0] = (this[0].toInt() xor 1).toByte() }
                assertThrows(IllegalStateException::class.java) { owner.sealRecoveryKeyBackup(backupKey, wrongSeed, HostIdentityCrypto::publicKey) }
                wrongSeed.fill(0)
                assertThrows(IOException::class.java) { owner.openTrustConfigurationBackup(backup, backupKey) }
                val hex = HexFormat.of()
                val localPeer = owner.getSnapshot().localPeer
                val peerKey = protectedIdentity(File(profile, "new-device")).initialize()
                val admission = StoredAdmission("01".repeat(16), "02".repeat(16), localPeer,
                    hex.formatHex(HostIdentityCrypto.initialPeerId(peerKey)), 1, hex.formatHex(peerKey),
                    "03".repeat(32), "04".repeat(32), "05".repeat(16), 1, "f".repeat(16), "06".repeat(32), false)
                val recoveryProof = owner.useRecoveryKeyBackupForAdmission(backup, backupKey, admission,
                    HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
                assertTrue(HostIdentityCrypto.verify(key, owner.getRecoveryEnrollmentMessage(admission), recoveryProof))
                val wrongKey = backupKey.copyOf().apply { this[0] = (this[0].toInt() xor 1).toByte() }
                assertThrows(java.security.GeneralSecurityException::class.java) {
                    owner.useRecoveryKeyBackupForAdmission(backup, wrongKey, admission, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
                }
                wrongKey.fill(0)
                val configurationOnly = owner.sealTrustConfigurationBackup(backupKey)
                assertThrows(IOException::class.java) {
                    owner.useRecoveryKeyBackupForAdmission(configurationOnly, backupKey, admission, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
                }
                assertThrows(IllegalStateException::class.java) {
                    owner.stageRecoveredDomainAdmission(admission.copy(permissionDigest = "07".repeat(32)), recoveryProof)
                }
                val staged = owner.stageRecoveredDomainAdmission(admission, recoveryProof)
                assertTrue(staged === owner.stageRecoveredDomainAdmission(admission, recoveryProof))
                assertFalse(owner.isCurrentConfirmedAdmission(staged))
                val next = admission.copy(instance = "07".repeat(16), authorization = "08".repeat(16), grantRevision = 2)
                val accepted = owner.stageRecoveredDomainAdmission(next,
                    HostIdentityCrypto.sign(seed, owner.getRecoveryEnrollmentMessage(next)))
                owner.confirmLongTermAdmission(accepted)
                assertTrue(owner.isCurrentConfirmedAdmission(accepted))
                owner.revokeRecoveryKey(1)
                assertThrows(IllegalStateException::class.java) {
                    owner.useRecoveryKeyBackupForAdmission(backup, backupKey, admission, HostIdentityCrypto::publicKey, HostIdentityCrypto::sign)
                }
                backupKey.fill(0)
                assertThrows(IllegalStateException::class.java) { owner.confirmLongTermAdmission(staged) }
                assertThrows(IllegalStateException::class.java) { owner.stageRecoveredDomainAdmission(admission, recoveryProof) }
                assertTrue(owner.isCurrentConfirmedAdmission(accepted))
                assertThrows(IllegalStateException::class.java) { owner.registerRecoveryKey(key, proof) }
                assertThrows(IllegalStateException::class.java) { owner.revokeRecoveryKey(1) }
                owner.getSnapshot().localPeer
            }
            open().use { reopened ->
                assertEquals(originalPeer, reopened.getSnapshot().localPeer)
                assertNull(reopened.getSnapshot().recoveryAuthority!!.publicKey)
                assertEquals(2L, reopened.getSnapshot().recoveryAuthority!!.revision)
                assertEquals("07".repeat(16), reopened.getSnapshot().admissions!!.single().instance)
            }
            val file = File(profile, "nextcore2/state.json")
            val original = file.readText()
            val signature = open().use { it.getSnapshot().recoveryAuthority!!.rootSignature }
            assertTrue(signature in original)
            file.writeText(original.replace(signature, "0".repeat(128)))
            assertThrows(IOException::class.java) { open().close() }
        } finally { seed.fill(0); check(profile.deleteRecursively()) }
    }

    @Test fun firstDomainsHaveSeparateAuthorityAndRejectRawEnrollment() {
        val test = Files.createTempDirectory("modi-first-domains-").toFile()
        try {
            val a = File(test, "a")
            val b = File(test, "b")
            val deviceA = protectedIdentity(a)
            val rootA = protectedIdentity(a, trustDomainRoot = true)
            val deviceB = protectedIdentity(b)
            val rootB = protectedIdentity(b, trustDomainRoot = true)
            assertThrows(IllegalArgumentException::class.java) {
                NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId, deviceA).close()
            }
            assertThrows(IllegalArgumentException::class.java) {
                NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId, rootB).close()
            }
            val domainA = NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId, rootA).use { state ->
                assertNull(state.getSnapshot().trustDomain)
                assertEquals(TrustBackupAvailability.Unavailable, state.getTrustBackupAvailability())
                assertThrows(IllegalStateException::class.java) { state.captureTrustConfiguration() }
                state.createFirstTrustDomain().also { domain ->
                    assertNotEquals(domain.authorityPeer, state.getSnapshot().localPeer)
                    assertFalse(deviceA.readPublicKey().contentEquals(rootA.readPublicKey()))
                    assertThrows(IllegalStateException::class.java) { state.createFirstTrustDomain() }
                }
            }
            NextCoreStateStore.openBound(b, deviceB, HostIdentityCrypto::initialPeerId, rootB).use { stateB ->
                val domainB = stateB.createFirstTrustDomain()
                assertNotEquals(domainA.id, domainB.id)
                assertNotEquals(domainA.authorityPeer, domainB.authorityPeer)
                assertTrue(stateB.getSnapshot().admissions!!.isEmpty())
                assertThrows(IOException::class.java) { NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId).close() }
                NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId, rootA, HostIdentityCrypto::verify).use { stateA ->
                    val snapshot = stateA.getSnapshot()
                    assertEquals(3, snapshot.schemaVersion)
                    assertEquals(domainA, snapshot.trustDomain)
                    val raw = StoredAdmission("01".repeat(16), "02".repeat(16), snapshot.localPeer, stateB.getSnapshot().localPeer,
                        1, HexFormat.of().formatHex(deviceB.readPublicKey()), "03".repeat(32), "04".repeat(32), "05".repeat(16),
                        1, "f".repeat(16), "00".repeat(32), false)
                    assertThrows(IllegalStateException::class.java) { stateA.stageLongTermAdmission(raw) }
                    assertTrue(stateA.getSnapshot().admissions!!.isEmpty())
                    val remembered = PeerId.parse(raw.remotePeer)
                    stateA.remember(remembered, "nearby alias")
                    assertThrows(IllegalStateException::class.java) {
                        stateA.beginManualRecovery("protocol.test", remembered, TransportProviderId.parse("community.test"))
                    }
                    assertNull(stateA.tryReserveAttempt("protocol.test"))
                    val challenge = stateA.getDomainEnrollmentMessage(raw)
                    assertEquals(363, challenge.size)
                    val foreign = rootB.sign(rootB.readPublicKey(), challenge)
                    assertThrows(IllegalStateException::class.java) { stateA.stageDomainAdmission(raw, foreign) }
                    val proof = rootA.sign(rootA.readPublicKey(), challenge)
                    assertThrows(IllegalStateException::class.java) { stateA.stageDomainAdmission(raw.copy(grantRevision = 2), proof) }
                    assertThrows(IllegalStateException::class.java) { stateA.stageDomainAdmission(raw.copy(permissionDigest = "06".repeat(32)), proof) }
                    assertTrue(stateA.getSnapshot().admissions!!.isEmpty())
                    val granted = stateA.stageDomainAdmission(raw, proof)
                    assertFalse(stateA.isCurrentConfirmedAdmission(granted))
                    assertSame(granted, stateA.stageDomainAdmission(raw, proof))
                    stateA.confirmLongTermAdmission(granted)
                    assertTrue(stateA.isCurrentConfirmedAdmission(granted))
                    val issuerKey = deviceB.readPublicKey()
                    val deviceC = protectedIdentity(File(test, "c"))
                    val keyC = deviceC.initialize()
                    val leaf = raw.copy(instance = "06".repeat(16), authorization = "06".repeat(16),
                        remotePeer = HostIdentityCrypto.initialPeerId(keyC).toProtocolPeerId().value, publicKey = HexFormat.of().formatHex(keyC))
                    assertThrows(IllegalStateException::class.java) { stateA.getDomainDelegationMessage(leaf, keyC) }
                    val issuerProof = deviceB.sign(issuerKey, stateA.getDomainEnrollmentMessage(leaf))
                    assertThrows(IllegalStateException::class.java) { stateA.stageDomainAdmission(leaf, issuerProof) }
                    val rootProof = rootA.sign(rootA.readPublicKey(), stateA.getDomainDelegationMessage(leaf, issuerKey))
                    val scoped = stateA.stageDelegatedDomainAdmission(leaf, issuerKey, rootProof, issuerProof)
                    stateA.confirmLongTermAdmission(scoped)
                    assertTrue(stateA.isCurrentConfirmedAdmission(scoped))
                    assertEquals(raw.remotePeer, stateA.getSnapshot().admissions!!.single { it.instance == leaf.instance }.issuerPeer)
                    val pendingLeaf = leaf.copy(instance = "07".repeat(16), authorization = "07".repeat(16), grantRevision = 3)
                    assertThrows(IllegalStateException::class.java) {
                        stateA.stageDelegatedDomainAdmission(pendingLeaf, issuerKey, rootProof, issuerProof)
                    }
                    val pending = stateA.stageDelegatedDomainAdmission(pendingLeaf, issuerKey,
                        rootA.sign(rootA.readPublicKey(), stateA.getDomainDelegationMessage(pendingLeaf, issuerKey)),
                        deviceB.sign(issuerKey, stateA.getDomainEnrollmentMessage(pendingLeaf)))
                    assertEquals(TrustBackupAvailability.ConfigurationOnly, stateA.getTrustBackupAvailability())
                    val beforeRevocation = stateA.captureTrustConfiguration()
                    assertTrue(beforeRevocation.grants.none { it.revision == 3L })
                    assertTrue(beforeRevocation.grants.any { it.issuerPeer == raw.remotePeer && it.peerId == leaf.remotePeer })
                    val independent = leaf.copy(instance = "08".repeat(16), authorization = "08".repeat(16))
                    val independentProof = rootA.sign(rootA.readPublicKey(), stateA.getDomainEnrollmentMessage(independent))
                    val independentGrant = stateA.stageDomainAdmission(independent, independentProof)
                    stateA.confirmLongTermAdmission(independentGrant)
                    val importKey = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
                    val stagedFirst = stateA.stageTrustConfigurationImport(stateA.sealTrustConfigurationBackup(importKey), importKey)
                    assertTrue(raw.remotePeer in stateA.commitTrustConfigurationImport(stagedFirst).pendingPeers)
                    val stagedBeforeRevocation = stateA.stageTrustConfigurationImport(
                        stateA.sealTrustConfigurationBackup(importKey), importKey)
                    importKey.fill(0)
                    assertTrue(raw.remotePeer in stagedBeforeRevocation.preview.pendingPeers)
                    stateA.revoke(remembered)
                    assertThrows(IllegalStateException::class.java) { stateA.commitTrustConfigurationImport(stagedBeforeRevocation) }
                    assertEquals(leaf.remotePeer, stateA.getSnapshot().pendingTrustImport!!.pendingPeers.single())
                    assertFalse(stateA.isCurrentConfirmedAdmission(scoped))
                    assertThrows(IllegalStateException::class.java) { stateA.confirmLongTermAdmission(pending) }
                    assertTrue(stateA.isCurrentConfirmedAdmission(independentGrant))
                    val evidence = stateA.captureTrustConfiguration()
                    assertEquals(stateA.getSnapshot().revision, evidence.sourceRevision)
                    assertEquals(domainA, evidence.domain)
                    assertEquals(remembered.value, evidence.revokedPeers.single())
                    assertEquals(leaf.remotePeer, evidence.peers.single().peerId)
                    assertEquals(domainA.authorityPeer, evidence.grants.single().issuerPeer)
                    val stale = stateA.previewTrustConfiguration(beforeRevocation)
                    assertEquals(TrustImportDisposition.StaleSource, stale.disposition)
                    assertTrue(stale.pendingPeers.isEmpty())
                    assertEquals(remembered.value, stale.blockedRevokedPeers.single())
                    val unverified = stateA.previewTrustConfiguration(beforeRevocation.copy(sourcePeer = leaf.remotePeer, sourceRevision = Long.MAX_VALUE))
                    assertEquals(TrustImportDisposition.PendingVerification, unverified.disposition)
                    assertEquals(leaf.remotePeer, unverified.pendingPeers.single())
                    assertEquals(remembered.value, unverified.blockedRevokedPeers.single())
                    assertEquals(TrustImportDisposition.ForeignDomain,
                        stateA.previewTrustConfiguration(beforeRevocation.copy(domain = domainB)).disposition)
                    assertEquals(evidence.sourceRevision, stateA.getSnapshot().revision)
                    val exportKey = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
                    try {
                        val restored = stateA.openTrustConfigurationBackup(stateA.sealTrustConfigurationBackup(exportKey), exportKey)
                        assertEquals(evidence, restored)
                    } finally { exportKey.fill(0) }
                    stateA.close()
                    NextCoreStateStore.openBound(a, deviceA, HostIdentityCrypto::initialPeerId, rootA, HostIdentityCrypto::verify).use { reopened ->
                        assertEquals(4, reopened.getSnapshot().schemaVersion)
                        assertEquals(leaf.remotePeer, reopened.getSnapshot().pendingTrustImport!!.pendingPeers.single())
                        assertFalse(reopened.isCurrentConfirmedAdmission(granted))
                        assertEquals(independent.instance, reopened.getSnapshot().admissions!!.single().instance)
                        assertThrows(IllegalStateException::class.java) { reopened.stageDomainAdmission(independent, independentProof) }
                        assertThrows(IllegalStateException::class.java) { reopened.stageDomainAdmission(raw, proof) }
                    }
                }
            }
        } finally { check(test.deleteRecursively()) }
    }

    private suspend fun handshake(accept: Boolean, sockets: Pair<DatagramSocket, DatagramSocket>? = null,
        temporary: Boolean = false, recover: Boolean = false, revokeLocal: Boolean = false, qr: Boolean = false,
        pake: Boolean = false, delivery: TransportDeliveryMode = TransportDeliveryMode.Message) {
        val root = Files.createTempDirectory("modi-candidate-admission-").toFile()
        val invitationScope = if (qr) OwnedResourceScope() else null
        try {
            val left = File(root, "left")
            val right = File(root, "right")
            val leftIdentity = protectedIdentity(left)
            val rightIdentity = protectedIdentity(right)
            val domainRoot = if (revokeLocal) protectedIdentity(left, trustDomainRoot = true) else null
            assertThrows(IllegalArgumentException::class.java) {
                NextCoreStateStore.openBound(left, rightIdentity, HostIdentityCrypto::initialPeerId).close()
            }
            NextCoreStateStore.openBound(left, leftIdentity, HostIdentityCrypto::initialPeerId, domainRoot, HostIdentityCrypto::verify).use { a ->
                if (domainRoot != null) a.createFirstTrustDomain()
                NextCoreStateStore.openBound(right, rightIdentity, HostIdentityCrypto::initialPeerId).use { b ->
                    runHandshake(accept, sockets, temporary, recover, revokeLocal, a, b, leftIdentity, rightIdentity, domainRoot, invitationScope, pake, delivery)
                    if (qr) {
                        assertFalse(File(left, "nextcore2/qr-consumption.bin").exists())
                        assertTrue(File(right, "nextcore2/qr-consumption.bin").exists())
                    }
                }
            }
            for ((path, identity) in listOf(left to leftIdentity, right to rightIdentity)) {
                assertThrows(IOException::class.java) { NextCoreStateStore.open(path).close() }
                NextCoreStateStore.openBound(path, identity, HostIdentityCrypto::initialPeerId,
                    domainRoot.takeIf { path == left }, HostIdentityCrypto::verify).use { reopened ->
                    val state = reopened.getSnapshot()
                    if (revokeLocal && path == left) {
                        assertTrue(state.admissions!!.isEmpty())
                        assertEquals(com.modi.connect.state.RememberedPeerPolicy.Revoked, state.peers.single().policy)
                        return@use
                    }
                    if (accept && !temporary) {
                        val admission = state.admissions!!.single()
                        assertEquals(state.localPeer, admission.localPeer)
                        assertTrue(admission.confirmed)
                        assertThrows(IllegalArgumentException::class.java) {
                            reopened.stageLongTermAdmission(admission.copy(localPeer = "f".repeat(64), confirmed = false,
                                instance = "f".repeat(32), authorization = "f".repeat(32)))
                        }
                        assertThrows(IllegalArgumentException::class.java) {
                            reopened.stageLongTermAdmission(admission.copy(remotePeer = "f".repeat(64), confirmed = false,
                                instance = "e".repeat(32), authorization = "e".repeat(32)))
                        }
                    } else assertNull(state.admissions)
                    assertTrue(state.peers.isEmpty())
                }
            }
            for (identity in listOf(leftIdentity, rightIdentity)) {
                assertEquals(32, identity.readPublicKey().size)
                assertTrue(runCatching { identity.initialize() }.isFailure)
            }
        } finally {
            invitationScope?.stop()
            check(root.deleteRecursively())
        }
    }

    private fun protectedIdentity(root: File, trustDomainRoot: Boolean = false): ProtectedLocalIdentity {
        // The JVM fixture has no Android KeyStore. Real Android wrapping uses the platform host.
        val protector = CandidateStorageProtector()
        return ProtectedLocalIdentity(root,
            protect = protector::protect,
            unprotect = protector::unprotect,
            derivePublicKey = HostIdentityCrypto::publicKey,
            signExact = HostIdentityCrypto::sign,
            trustDomainRoot = trustDomainRoot,
        )
    }

    private class CandidateStorageProtector {
        private val wrappingKey = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        fun protect(secret: ByteArray): ByteArray {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, wrappingKey) }
            return cipher.iv + cipher.doFinal(secret)
        }
        fun unprotect(blob: ByteArray): ByteArray = Cipher.getInstance("AES/GCM/NoPadding").run {
            init(Cipher.DECRYPT_MODE, wrappingKey, GCMParameterSpec(128, blob, 0, 12))
            doFinal(blob, 12, blob.size - 12)
        }
    }

    private suspend fun runHandshake(accept: Boolean, sockets: Pair<DatagramSocket, DatagramSocket>?, temporary: Boolean,
        recover: Boolean, revokeLocal: Boolean, left: NextCoreStateStore, right: NextCoreStateStore,
        leftIdentity: ProtectedLocalIdentity, rightIdentity: ProtectedLocalIdentity, leftDomainRoot: ProtectedLocalIdentity?,
        invitationScope: IResourceScope?, pake: Boolean, delivery: TransportDeliveryMode) {
        val qr = invitationScope != null
        val qrWall = 1_900L
        val qrExpiry = 2_000L
        val hex = HexFormat.of()
        val entry = when { qr -> 1; pake -> 3; else -> 2 }
        val pakeParameters = if (pake) vector("parametersHex") else null
        val pakeRegistration = pakeParameters?.copyOfRange(0, 16)
        val pakeProtector = if (pake) CandidateStorageProtector() else null
        val pakeWindow = if (pakeParameters != null && pakeRegistration != null && pakeProtector != null) {
            val record = vector("verifierHex")
            val digest = hex.formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(pakeParameters))
            try { right.storePakeVerifierRecord(hex.formatHex(pakeRegistration), digest, record, pakeProtector::protect) }
            finally { record.fill(0) }
            right.beginPakeVerification(hex.formatHex(pakeRegistration), qrWall, qrExpiry, 1)
        } else null
        val issuer = invitationScope?.let {
            ProtocolInvitationIssuer(PeerId.parse(right.getSnapshot().localPeer), rightIdentity::readPublicKey) {
                java.time.Instant.ofEpochSecond(qrWall)
            }
        }
        val issued = issuer?.issue(
            listOf(ProtocolInvitationEndpoint(TransportProviderId.parse("community.test"), TransportEndpoint.parse("fixture:qr"))),
            java.time.Instant.ofEpochSecond(qrExpiry), checkNotNull(invitationScope),
        )
        val qrId = issued?.let {
            val preview = ProtocolSession.inspectInvitationPresentation(it.presentation, qrWall, qrExpiry - qrWall)
            assertEquals(right.getSnapshot().localPeer, hex.formatHex(preview.targetPeer()))
            assertArrayEquals(rightIdentity.readPublicKey(), preview.identityKey())
            assertEquals(qrExpiry, preview.expiresUnixSeconds)
            preview.invitationId()
        }
        val registration = qrId ?: pakeRegistration
        class Peer(val id: Byte, val role: Byte, private val socket: DatagramSocket?, private val store: NextCoreStateStore,
            private val identityOwner: ProtectedLocalIdentity, private val domainRoot: ProtectedLocalIdentity? = null,
            private val logicalSession: ByteArray) {
            val keyReference = byteArrayOf(id, 1)
            val public = identityOwner.readPublicKey()
            val identity = HostIdentityCrypto.initialPeerId(public)
            init { assertEquals(store.getSnapshot().localPeer, identity.toProtocolPeerId().value) }
            val instance = ByteArray(16) { id }
            val incoming = ArrayDeque<ByteArray>()
            val outgoing = ArrayDeque<ByteArray>()
            var managedIngress: (suspend (ByteArray) -> Unit)? = null
            var provisionalWriter: (suspend (ByteArray) -> TransportSendReceipt)? = null
            private var expectedDatagrams = 0
            var receivedDatagrams = 0
                private set
            var confirmations = 0
            var confirmationRequest: ProtocolHostConfirmation.Request? = null
            var signed = 0
            var evaluation = 0
            var commits = 0
            var admitAllowed = qr || pake
            private val expectedPairingPeer = if (qr || pake) (if (role == 0.toByte()) right else left).getSnapshot().localPeer else null
            var channelAllowed = false
            var channel = 0
            var channelClosing = false
            var channelClosed = false
            var peerReceived = false
            var heldRelease: ByteArray? = null
            var delivered = 0
            val business = ByteArray(16) { (id + 10).toByte() }
            val budget = ByteArray(16) { (id + 20).toByte() }
            suspend fun write(bytes: ByteArray): TransportSendReceipt {
                if (socket != null) socket.send(DatagramPacket(bytes, bytes.size))
                outgoing.add(bytes)
                return TransportSendReceipt(bytes.size)
            }
            val ownership = ProtocolUsageHandoff { bytes -> (provisionalWriter ?: ::write)(bytes) }
            private var releases = 0
            val io = ProtocolHostIo(instance, 1, 2, send = ownership::send, release = { ownership.release(); releases++ })
            private var recoveryIo: ProtocolHostIo? = null
            private var primaryPath: ByteArray? = null
            private var activeAlias = 1
            private var window: TemporaryAuthorization? = null
            val deadline get() = window?.deadlineUs
            val signer = ProtocolHostSignature(io, instance, keyReference) { bytes ->
                signed++
                identityOwner.sign(public, bytes)
            }
            val admission = ProtocolHostAdmission(io, instance)
            val confirmation = ProtocolHostConfirmation(io)
            val projection = ProtocolHostSessionState(instance)
            private val qrPairing = if (issuer != null && qrId != null && issued != null) {
                ProtocolHostQrPairing(
                    io, hex.formatHex(qrId), PeerId.parse(checkNotNull(expectedPairingPeer)),
                    fetch = { request ->
                        if (role == 1.toByte()) issuer.borrowMaterial(request.registrationId)
                        else {
                            val carrier = java.util.Base64.getUrlDecoder().decode(issued.presentation.removePrefix("modi://pair/1/"))
                            try { packet(Long.SIZE_BYTES + carrier.size) { putLong(qrWall); put(carrier) } }
                            finally { carrier.fill(0) }
                        }
                    },
                    consume = if (role == 1.toByte()) { request ->
                        issuer.consume(request) { use, expiry, now ->
                            store.tryConsumeQrInvitation(QrInvitationUse(use.registrationId, use.peer.value,
                                use.attempt, use.bindingDigest, 1, expiry), now)
                        }
                    } else null,
                )
            } else null
            val admissionFlow = ProtocolHostAdmissionFlow(admission, projection, evaluate = { request ->
                val remote = request.remotePeer.toProtocolPeerId()
                require(admitAllowed && (request.entry == 2 && confirmationRequest?.peer == remote ||
                    qrPairing?.matchesAdmission(request) == true ||
                    entry == 3 && request.entry == 3 && expectedPairingPeer == remote.value))
                ProtocolHostGrant(instance, 2, -1, ByteArray(32) { 77 })
            }, stage = ::stageAdmission)

            private fun stageAdmission(request: ProtocolHostAdmission.Request): () -> Unit {
                check(!temporary)
                val grant = checkNotNull(request.prepared)
                val hex = HexFormat.of()
                val record = StoredAdmission(hex.formatHex(instance), hex.formatHex(request.logicalSession),
                    hex.formatHex(identity), hex.formatHex(request.remotePeer), request.identityAlgorithm, hex.formatHex(request.publicKey),
                    hex.formatHex(request.bindingDigest), hex.formatHex(request.mechanismDigest), hex.formatHex(grant.authorization),
                    grant.revision, grant.deadlineUs.toULong().toString(16).padStart(16, '0'), hex.formatHex(grant.permissionDigest), false)
                val pending = if (domainRoot == null) store.stageLongTermAdmission(record) else store.stageDomainAdmission(
                    record, domainRoot.sign(domainRoot.readPublicKey(), store.getDomainEnrollmentMessage(record)),
                )
                assertFalse(store.getSnapshot().admissions!!.single().confirmed)
                assertFalse(store.isCurrentConfirmedAdmission(pending))
                return {
                    store.confirmLongTermAdmission(pending)
                    projection.bindLongTermAuthority { store.isCurrentConfirmedAdmission(pending) }
                }
            }
            val native = ProtocolSession.create(ProtocolHostSessionConfiguration.encode(
                role == 1.toByte(), entry.toByte(), if (temporary) 2 else 1, identity,
                expectedPairingPeer?.let(hex::parseHex), logicalSession, instance, keyReference, public,
                registration ?: byteArrayOf(), instance, instance,
            ))
            val connectionId = ConnectionId.new()
            val descriptor = TransportProviderDescriptor(TransportProviderId.parse("community.test"), delivery, 1200)
            fun path(): ByteArray = io.addPath(instance, connectionId.value, descriptor, byteArrayOf(1), instance, 1)

            fun receive(bytes: ByteArray, now: Long): Int = native.drive((recoveryIo ?: io).receive(bytes), now, 1).status
            suspend fun transferFrom(other: Peer) {
                suspend fun deliver(record: ByteArray) {
                    val ingress = managedIngress
                    if (ingress == null) incoming.add(record) else ingress(record)
                }
                if (socket == null) {
                    while (other.outgoing.isNotEmpty()) deliver(other.outgoing.removeFirst())
                    return
                }
                expectedDatagrams += other.outgoing.size
                other.outgoing.clear()
                while (expectedDatagrams > 0) {
                    val packet = DatagramPacket(ByteArray(1201), 1201)
                    try {
                        socket.receive(packet)
                    } catch (_: SocketTimeoutException) {
                        break
                    }
                    check(packet.length <= 1200)
                    deliver(packet.data.copyOf(packet.length))
                    expectedDatagrams--
                    receivedDatagrams++
                }
            }
            private var clock = 0L
            private var pendingCommitReceipt: ByteArray? = null
            private var commitBackpressure = 0
            private val pakeVerifier = if (pakeParameters != null && pakeWindow != null && pakeProtector != null && role == 1.toByte())
                ProtocolHostPakeVerifier(io, pakeParameters) { request, digest, use ->
                    request.peer.value == expectedPairingPeer && store.withPakeVerifierRecord(request.registrationId, digest,
                        pakeWindow, request.attempt, qrWall, pakeProtector::unprotect, use)
                } else null
            val pump = ProtocolHostDriver(
                io, signer, { native.tryPoll() },
                { receipt, at ->
                    if (receipt === pendingCommitReceipt && commitBackpressure++ == 0) {
                        assertEquals(0, commits)
                        assertNull(projection.verifiedPeer())
                        5
                    } else {
                        native.drive(receipt, at, 1).status
                    }
                },
                { clock },
                { alias, generation -> recoveryIo.takeIf { alias == activeAlias && generation == alias + 1L } },
                { projection.maintainAuthority(io, clock) },
                qrPairing,
                pakeVerifier,
            ) { opcode, output, now ->
                    when (opcode) {
                        4 -> {
                            confirmations++
                            confirmationRequest = confirmation.read(output)
                            null
                        }
                        14 -> {
                            if (pakeParameters != null) {
                                val setup = ProtocolHostPairingMaterial.matches(output, 3, 1)
                                val request = ProtocolHostPairingMaterial.read(io, output, 3, if (setup) 1 else 2)
                                assertEquals(expectedPairingPeer, request.peer.value)
                                val material = if (setup) packet(5 + pakeParameters.size) {
                                    put(1); putShort(pakeParameters.size.toShort()); put(pakeParameters); putShort(0)
                                } else {
                                    val password = vector("passwordHex")
                                    try { assertEquals(ProtocolSession.OK, native.preparePake(request.operation, password)) }
                                    finally { password.fill(0) }
                                    byteArrayOf(1)
                                }
                                return@ProtocolHostDriver ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 3, material))
                            }
                            error("Unexpected native pairing output")
                        }
                        3 -> {
                            check(admitAllowed) { "Unconfirmed pairing entered admission" }
                            val request = admission.read(output)
                            assertEquals(32, request.publicKey.size)
                            val prepared = request.prepared
                            if (prepared == null) evaluation++ else {
                                assertEquals(1, evaluation)
                                assertArrayEquals(instance, prepared.authorization)
                                assertEquals(2L, prepared.revision)
                                assertEquals(-1L, prepared.deadlineUs)
                                val changed = prepared.copy(revision = 3)
                                check(runCatching { admission.approve(request, changed, now) }.isFailure)
                                check(runCatching { admission.approve(request, prepared, request.deadlineUs) }.isFailure)
                            }
                            val receipt = admissionFlow.complete(output, now)
                            if (prepared == null) receipt else {
                                pendingCommitReceipt = receipt.command
                                ProtocolHostReceipt(receipt.command) {
                                    check(commitBackpressure >= 2)
                                    pendingCommitReceipt = null
                                    receipt.accepted?.invoke()
                                    commits++
                                }
                            }
                        }
                        7, 10, 16, 17, 18 -> {
                            if (opcode == 16 && output[76] == 4.toByte() &&
                                ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN).getInt(32) == activeAlias
                            )
                                primaryPath = output.copyOfRange(32, 52)
                            projection.observe(output, now)
                            null
                        }
                        5 -> {
                            check(channelAllowed)
                            val request = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
                            channel = request.getInt(40)
                            ProtocolHostReceipt(io.command(5, packet(128) {
                                // The counted proposal starts at 46, then control ID and channel take 12 bytes.
                                putLong(request.getLong(32)); putInt(channel); put(output.copyOfRange(58, 74)); put(business); put(1)
                                put(budget); putLong(1); put(3); put(1); blob("community.test")
                                putLong(1024); putLong(2048); putShort(0)
                            }))
                        }
                        8 -> {
                            val alias = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN).getInt(32)
                            if (output[36].toInt() == 3) channel = alias
                            if (output[36].toInt() == 5 && alias == channel) channelClosing = true
                            if (output[36].toInt() == 6 && alias == channel) channelClosed = true
                            null
                        }
                        12 -> {
                            val alias = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN).getInt(32)
                            if (alias == channel && output[44].toInt() == 2) peerReceived = true
                            null
                        }
                        6 -> {
                            check(channelAllowed)
                            val reader = ProtocolHostMessage(io, instance, channel, business, 1 - role.toInt(), 512)
                            val delivery = reader.read(output)
                            assertArrayEquals("scoped payload".encodeToByteArray(), delivery.message.payload)
                            assertEquals(com.modi.connect.core.channels.ChannelSequence.from(1uL, 64), delivery.message.sequence)
                            check(heldRelease == null)
                            heldRelease = reader.release(delivery)
                            delivered++
                            null
                        }
                        else -> null
                    }
            }
            suspend fun outputs(now: Long) {
                clock = now
                if (pump.drain(32)) check(!pump.drain(32)) { "Fixture has excess native output" }
            }

            suspend fun losePath(now: Long) {
                val revoke = packet(22) { put(checkNotNull(primaryPath)); putShort(0) }
                assertEquals(ProtocolSession.OK, native.drive(io.command(3, revoke), now, 1).status)
                outputs(now)
                assertEquals(activeAlias, releases)
                assertEquals(ProtocolSessionPhase.Recovering, projection.phase)
            }

            fun beginRecovery(remote: Peer, now: Long) {
                val peer = remote.identity.toProtocolPeerId()
                val logical = SessionId.parse(HexFormat.of().formatHex(logicalSession))
                val authorization = window ?: TemporaryAuthorization(peer, logical) { clock }.also {
                    window = it
                    projection.bindTemporaryLifetime({ it.isActive }, { it.deadlineUs })
                }
                val alias = activeAlias + 1
                val cycle = ByteArray(16) { (65 + alias).toByte() }
                val request = projection.prepareFreshRecovery(io, cycle, now, emptyList()) { generation, completedAt ->
                    assertTrue(authorization.recordVerifiedReconnect(peer, logical, generation, completedAt))
                }
                assertEquals(ProtocolSession.OK, native.drive(request.command, now, 1).status)
                request.accepted?.invoke()
                activeAlias = alias
                val usage = ByteArray(16) { (id + 10 + alias).toByte() }
                val owner = ProtocolHostIo(instance, alias, alias + 1L, send = ::write, release = { releases++ })
                recoveryIo = owner
                val path = owner.addPath(usage, ConnectionId.new().value, descriptor, byteArrayOf(2), usage, 1)
                assertEquals(ProtocolSession.OK, native.drive(path, now, 1).status)
            }

            suspend fun expire(now: Long) {
                clock = now - 1
                val before = native.drive(ByteArray(0), clock, 1)
                assertEquals(6, before.phase)
                assertEquals(now, before.deadlineUs)
                clock = now
                assertFalse(checkNotNull(window).isActive)
                assertEquals(ProtocolSessionPhase.Revoked, projection.phase)
                assertNull(projection.verifiedPeer())
                assertEquals(ProtocolSession.OK, native.drive(ByteArray(0), now, 1).status)
                outputs(now)
                assertEquals(activeAlias, releases)
            }

            suspend fun close(now: Long = 102) {
                clock = now
                pump.requestStop {
                    val request = native.stop(now)
                    assertTrue(request.status == ProtocolSession.OK || request.status == ProtocolSession.BUSY)
                }
                outputs(now)
                assertEquals(ProtocolSession.OK, native.drive(ByteArray(0), now, 1).status)
                outputs(now)
                assertEquals(10, native.getSnapshot().phase)
                assertEquals(ProtocolSessionPhase.Closed, projection.phase)
                pump.close()
                native.close()
            }
        }
        val logicalSession = ByteArray(16).also(java.security.SecureRandom()::nextBytes)
        val a = Peer(41, 0, sockets?.first, left, leftIdentity, leftDomainRoot, logicalSession)
        assertEquals(ProtocolSession.OK, a.native.drive(a.path(), 0, 1).status)
        a.outputs(0)
        val incomingOffer = ProtocolSession.inspectIncomingOffer(a.outgoing.first())
        assertEquals(ProtocolSession.OK, incomingOffer.status)
        assertEquals(entry, incomingOffer.entry)
        assertEquals(if (temporary) 2 else 1, incomingOffer.mode)
        assertArrayEquals(registration ?: ByteArray(16), incomingOffer.invitation())
        assertArrayEquals(logicalSession, incomingOffer.logicalSession())
        val b = Peer(42, 1, sockets?.second, right, rightIdentity, logicalSession = incomingOffer.logicalSession())
        assertNull(b.projection.verifiedPeer())
        assertEquals(ProtocolSession.OK, b.native.drive(b.path(), 0, 1).status)
        suspend fun turn(now: Long) {
            for ((peer, other) in listOf(a to b, b to a)) {
                peer.transferFrom(other)
                assertEquals(ProtocolSession.OK, peer.native.drive(ByteArray(0), now, 1).status)
                while (peer.incoming.isNotEmpty()) {
                    val status = peer.receive(peer.incoming.first(), now)
                    if (status == 5) break
                    assertEquals("receive on peer ${peer.id} at $now, phase ${peer.native.getSnapshot().phase}", ProtocolSession.OK, status)
                    peer.incoming.removeFirst()
                }
                peer.outputs(now)
            }
        }
        if (qr || pake) {
            for (now in 1L..64L) {
                turn(now)
                if (a.native.getSnapshot().phase == 6 && b.native.getSnapshot().phase == 6) break
            }
            for (peer in listOf(a, b)) {
                assertEquals(0, peer.confirmations)
                assertEquals(1, peer.commits)
                assertEquals(ProtocolSessionPhase.Authenticated, peer.projection.phase)
                peer.close()
            }
            if (issuer != null && qrId != null) assertNull(issuer.borrowMaterial(hex.formatHex(qrId)))
            if (pakeRegistration != null && pakeWindow != null)
                assertFalse(right.tryReservePakeAttempt(hex.formatHex(pakeRegistration), pakeWindow, "7".repeat(32), qrWall + 1))
            return
        }
        suspend fun advancePairing() {
            for (now in 1L..30L) {
                turn(now)
                if (a.confirmations == 1 && b.confirmations == 1) break
            }
            for (peer in listOf(a, b)) {
                assertEquals(1, peer.signed)
                assertEquals(1, peer.confirmations)
                assertEquals(4, peer.native.getSnapshot().phase)
                assertEquals(ProtocolSessionPhase.Authenticating, peer.projection.phase)
                assertNull(peer.projection.verifiedPeer())
                peer.admitAllowed = accept
                val request = checkNotNull(peer.confirmationRequest)
                assertEquals((if (peer === a) b else a).identity.toProtocolPeerId(), request.peer)
                val answer = peer.confirmation.respond(request, accept, 31)
                assertEquals(ProtocolSession.OK, peer.native.drive(answer, 31, 1).status)
            }
            assertEquals(a.confirmationRequest?.digits, b.confirmationRequest?.digits)
        }
        if (accept) {
            suspend fun finishAdmission() {
                advancePairing()
                for (now in 32L..70L) {
                    turn(now)
                    if (a.native.getSnapshot().phase == 6 && b.native.getSnapshot().phase == 6) break
                }
                for (peer in listOf(a, b)) {
                    assertEquals(1, peer.evaluation)
                    assertEquals(1, peer.commits)
                    assertEquals(6, peer.native.getSnapshot().phase)
                    assertEquals(ProtocolSessionPhase.Authenticated, peer.projection.phase)
                    peer.channelAllowed = true
                    val catalog = packet(64) {
                        putShort(1); blob("community.example"); blob("1"); put(3); put(7); putInt(512)
                    }
                    val catalogCommand = peer.io.command(18, packet(80) {
                        putLong(1); putShort(catalog.size.toShort()); put(catalog)
                    })
                    assertEquals(0, peer.native.drive(catalogCommand, 71, 1).status)
                }
            }
            if (recover) {
                finishAdmission()
                for (now in 71L..75L) turn(now)
                assertNull(a.deadline)
                assertNull(b.deadline)
                suspend fun restore(start: Long) {
                    a.losePath(start)
                    b.losePath(start)
                    a.beginRecovery(b, start + 1)
                    b.beginRecovery(a, start + 1)
                    for (now in start + 1..start + 24) {
                        turn(now)
                        if (a.projection.verifiedPeer() != null && b.projection.verifiedPeer() != null) break
                    }
                    for (peer in listOf(a, b)) assertEquals(ProtocolAuthorizationMode.Temporary, peer.projection.authorizationMode())
                }
                restore(76)
                val deadlines = listOf(a, b).map { peer ->
                    checkNotNull(peer.deadline).also { assertTrue(it - TemporaryAuthorization.WindowUs in 77L..100L) }
                }
                turn(101)
                restore(102)
                assertEquals(deadlines, listOf(a.deadline, b.deadline))
                val expiredAt = deadlines.max()
                for ((peer, deadline) in listOf(a, b).zip(deadlines)) {
                    peer.expire(deadline)
                    peer.close(expiredAt)
                }
                return
            }
            if (revokeLocal) {
                finishAdmission()
                for (now in 71L..75L) turn(now)
                left.revoke(b.identity.toProtocolPeerId())
                assertEquals(ProtocolSessionPhase.Revoked, a.projection.phase)
                assertNull(a.projection.verifiedPeer())
                assertEquals(a.identity.toProtocolPeerId(), b.projection.verifiedPeer())
                a.outputs(76)
                a.close()
                b.close()
                return
            }
            val local = PeerId.parse(HexFormat.of().formatHex(a.identity))
            val remote = PeerId.parse(HexFormat.of().formatHex(b.identity))
            val protocolOwner = PluginInstanceId.new()
            val registry = SessionRegistry(local)
            var provisionalCloses = 0
            var finalCloses = 0
            var wireCloses = 0
            var readerStarts = 0
            var readerStops = 0
            var managedSends = 0
            var bound: ProtocolSessionBinding? = null
            var withdrawalSubmitted: kotlinx.coroutines.CompletableDeferred<Unit>? = null
            val businessOwner = PluginInstanceId.new()
            val channelScope = OwnedResourceScope()
            val expectedBusiness = BusinessInstanceId(ByteBuffer.wrap(a.business).let { java.util.UUID(it.long, it.long) })
            val businessRequest = BusinessInstanceRequest(expectedBusiness, BusinessScope.forPeer(remote), ExecutionGeneration.from(1))
            val requestedChannel = ChannelId.parse("community.example/test")
            val purpose = CapabilityId.parse("community.example")
            var tick = 76L
            suspend fun settleChannel(predicate: () -> Boolean) {
                repeat(12) { if (predicate()) return; turn(tick++) }
                check(predicate()) { "Native Channel did not settle" }
            }
            val physicalInput = Channel<ByteArray>(1)
            val nativeInput = Channel<ByteArray>(1)
            val scope = CoroutineScope(currentCoroutineContext())
            var physicalReader: Job? = null
            val reader = ProtocolRecordReader(a.descriptor.deliveryMode, a.descriptor.maximumSendBytes, ::inspect)
            fun routeOwnedRecords(input: kotlinx.coroutines.flow.Flow<ByteArray>, endsConnection: Boolean): Job {
                a.managedIngress = {
                    if (delivery == TransportDeliveryMode.ByteStream) {
                        physicalInput.send(it.copyOfRange(0, 19))
                        physicalInput.send(it.copyOfRange(19, it.size))
                    } else physicalInput.send(it)
                    a.incoming.add(nativeInput.receive())
                }
                return scope.launch(start = CoroutineStart.UNDISPATCHED) {
                    reader.read(input, endsConnection).collect { nativeInput.send(it) }
                }
            }
            val wire = object : ITransportConnection {
                override val id = a.connectionId
                override val descriptor = a.descriptor
                override var state = TransportConnectionState.Connected
                    private set
                override suspend fun send(payload: ByteArray): TransportSendReceipt {
                    managedSends++
                    return a.write(payload)
                }
                override fun receive() = kotlinx.coroutines.flow.flow {
                    readerStarts++
                    try { physicalInput.receiveAsFlow().collect { emit(it) } }
                    finally { readerStops++ }
                }
                override suspend fun close() {
                    assertEquals(readerStarts, readerStops)
                    wireCloses++
                    state = TransportConnectionState.Closed
                }
            }
            val profile = object : IProtocolControl, IProtocolAdmissionControl {
                override fun getSnapshot() = ProtocolAvailability("0.2.0-alpha.1", "candidate", "candidate",
                    listOf("protocol.sessions", "protocol.admission").map { ProvidedService(CapabilityId.parse(it), "0.1.0") })
                override fun isCurrentAuthenticated(binding: ProtocolSessionBinding) =
                    binding == bound && a.projection.phase == ProtocolSessionPhase.Authenticated
                override suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage) =
                    error("Admission must retain its native owner")
                override suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage): IProtocolAdmissionLease {
                    assertEquals(a.connectionId, binding.connectionId)
                    assertTrue(usage.isActive)
                    assertEquals(ProtocolSessionPhase.Authenticating, a.projection.phase)
                    a.provisionalWriter = usage::send
                    val provisionalReader = routeOwnedRecords(usage.receive(), endsConnection = false)
                    try { finishAdmission() }
                    finally {
                        a.managedIngress = null
                        provisionalReader.cancelAndJoin()
                    }
                    assertEquals(1, readerStarts)
                    assertEquals(1, readerStops)
                    assertTrue(managedSends > 0)
                    return ProtocolAdmissionHandoff.fromNative(usage, protocolOwner, a.projection,
                        { finalUsage ->
                            assertFalse(usage.isActive)
                            assertEquals(a.connectionId, finalUsage.binding.connectionId)
                            bound = finalUsage.binding
                            a.ownership.transfer(finalUsage::send, finalUsage::release)
                            a.provisionalWriter = null
                            assertEquals(readerStarts, readerStops)
                            physicalReader = routeOwnedRecords(finalUsage.receive(), endsConnection = true)
                            object : IProtocolSessionLease, IProtocolAuthorizationStatus {
                                override fun getCurrentAuthorizationMode(binding: ProtocolSessionBinding) =
                                    if (binding == finalUsage.binding) a.projection.authorizationMode() else null
                                override fun getSnapshot() = ProtocolSessionSnapshot(finalUsage.binding, a.projection.phase, emptyList())
                                override fun watch() = a.projection.phases.map { nativePhase ->
                                    ProtocolSessionSnapshot(finalUsage.binding, nativePhase, emptyList())
                                }
                                override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest,
                                    channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection,
                                    resources: IResourceScope): IChannelLease {
                                    check(owner == businessOwner && request == businessRequest && channel == requestedChannel &&
                                        purpose.value == "community.example" && direction == ChannelFlowDirection.SendOnly)
                                    val open = a.io.command(12, packet(128) {
                                        put(a.business); blob(purpose.value); blob("1"); blob("fixture")
                                        put(3); put(1); putInt(512); putInt(0); putLong(2048); put(1); blob("community.test")
                                        put(a.budget); putLong(1); putShort(0)
                                    })
                                    assertEquals(0, a.native.drive(open, tick, 1).status)
                                    settleChannel { a.channel > 0 && a.channel == b.channel }
                                    return object : IChannelLease {
                                        override val ownerId = request.id
                                        override val sessionId = finalUsage.binding.sessionId
                                        override val channelId = channel
                                        override val generation = request.generation
                                        override fun receive() = error("Send-only lease")
                                        override suspend fun send(payload: ByteArray) {
                                            val send = a.io.command(4, packet(28 + payload.size) {
                                                putInt(a.channel); put(a.business); putInt(0); putInt(payload.size); put(payload)
                                            })
                                            assertEquals(0, a.native.drive(send, tick, 1).status)
                                        }
                                        override suspend fun release() {
                                            val close = a.io.command(6, packet(24) {
                                                putInt(a.channel); put(a.business); put(2); put(0); putShort(0)
                                            })
                                            assertEquals(0, a.native.drive(close, tick, 1).status)
                                            settleChannel { a.channelClosing && b.channelClosing }
                                            assertFalse(a.channelClosed)
                                            assertFalse(b.channelClosed)
                                            val receipt = checkNotNull(b.heldRelease)
                                            assertEquals(0, b.native.drive(receipt, tick, 1).status)
                                            b.heldRelease = null
                                            settleChannel { a.channelClosed }
                                        }
                                    }
                                }
                                override suspend fun close() {
                                    withdrawalSubmitted?.await()
                                    physicalReader?.cancelAndJoin()
                                    a.close()
                                    finalCloses++
                                }
                            }
                        }, { provisionalCloses++ })
                }
            }
            val directory = SessionDirectoryPlugin(registry, ConnectionLeasePool(registry), profile, { protocolOwner })
            val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { directory })))
            host.initialize()
            var primaryFailure: Throwable? = null
            try {
                val session = directory.admitConnection(wire, remote, ExecutionGeneration.from(2), false)
                assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase)
                assertEquals(if (temporary) null else remote, session.getLongTermPeer())
                assertEquals(0, provisionalCloses)
                assertEquals(2, readerStarts)
                for (now in 71L..75L) turn(now)
                val lease = session.openChannel(businessOwner, businessRequest, requestedChannel, purpose,
                    ChannelFlowDirection.SendOnly, channelScope)
                assertEquals(expectedBusiness, lease.ownerId)
                assertEquals(session.getSnapshot().binding.sessionId, lease.sessionId)
                lease.send("scoped payload".encodeToByteArray())
                settleChannel { b.delivered == 1 && a.peerReceived }
                assertEquals(1, b.delivered)
                assertEquals(0, a.delivered)
                if (sockets != null) {
                    assertTrue(a.receivedDatagrams > 0)
                    assertTrue(b.receivedDatagrams > 0)
                }
                lease.release()
                channelScope.stop()
                assertTrue(a.channelClosed)
                assertTrue(runCatching { lease.send(byteArrayOf(1)) }.isFailure)
                assertEquals(0, wireCloses)
                assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase)
                check(tick <= 101) { "Native Channel exceeded the test clock budget" }
                val staleWithdrawal = a.io.command(21, packet(26) {
                    put(a.instance); putLong(1); putShort(0)
                })
                assertEquals(9, a.native.drive(staleWithdrawal, 101, 1).status)
                assertFalse(a.projection.withdraw(a.instance, 1))
                assertEquals(ProtocolSessionPhase.Authenticated, a.projection.phase)
                val submitted = kotlinx.coroutines.CompletableDeferred<Unit>()
                withdrawalSubmitted = submitted
                try {
                    val withdrawal = checkNotNull(a.projection.prepareWithdrawal(a.io))
                    assertNull(a.projection.verifiedPeer())
                    assertSame(withdrawal, a.projection.prepareWithdrawal(a.io))
                    assertEquals(0, a.native.drive(withdrawal.command, 101, 1).status)
                    withdrawal.accepted?.invoke()
                } finally { submitted.complete(Unit) }
                assertNull(a.projection.prepareWithdrawal(a.io))
                assertFalse(a.projection.withdraw(a.instance, 2))
                kotlinx.coroutines.withTimeout(5000) {
                    while (session.getSnapshot().phase != ProtocolSessionPhase.Closed) kotlinx.coroutines.yield()
                }
                session.close()
                assertEquals(1, finalCloses)
                assertEquals(1, wireCloses)
                assertEquals(2, readerStops)
            } catch (error: Throwable) {
                primaryFailure = error
                throw error
            } finally {
                try {
                    host.shutdown()
                } catch (cleanup: Throwable) {
                    if (primaryFailure == null) throw cleanup
                    primaryFailure.addSuppressed(cleanup)
                } finally {
                    physicalReader?.cancelAndJoin()
                    physicalInput.cancel()
                    nativeInput.cancel()
                }
            }
        }
        if (!accept) {
            advancePairing()
            a.close()
        }
        b.close()
    }

    private fun inspect(bytes: ByteArray, count: Int, stream: Boolean): ProtocolRecordHint {
        val inspected = ProtocolSession.inspectRecord(if (count == bytes.size) bytes else bytes.copyOf(count), stream)
        return ProtocolRecordHint(when (inspected.status) {
            ProtocolSession.OK -> ProtocolRecordStatus.Complete
            ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
            else -> ProtocolRecordStatus.Invalid
        }, Math.toIntExact(inspected.bytes))
    }

    @Test fun nativeOwnerSettlesPartialWriteBeforeExactUsageRelease() = runBlocking {
        val config = vector("createHex").also { it[3] = 2 } // SAS, no invitation.
        var sends = 0
        var releases = 0
        val ownership = ProtocolUsageHandoff { error("Provisional writes have ended") }
        ownership.transfer({ sends++; TransportSendReceipt(it.size - 1) }, { releases++ })
        val pump = ProtocolHostIo(vector("stopHex").copyOfRange(12, 28), 1, 2,
            send = ownership::send, release = ownership::release)
        val provider = "community.test".encodeToByteArray()
        val descriptor = ByteBuffer.allocate(80 + provider.size).order(ByteOrder.LITTLE_ENDIAN).apply {
            put(ByteArray(16) { 51 }); putLong(2); put(ByteArray(16) { 52 })
            putShort(provider.size.toShort()); put(provider)
            put(0); putInt(1200); put(3); putShort(1); put(1)
            put(ByteArray(16) { 53 }); putLong(1); putInt(0)
        }
        val session = ProtocolSession.create(config)
        assertEquals(ProtocolSession.OK, session.drive(pump.command(2, descriptor.array().copyOf(descriptor.position())), 0, 1).status)
        while (true) {
            val output = session.tryPoll() ?: break
            when (output[2].toInt()) {
                1 -> {
                    val receipt = pump.complete(output)
                    assertEquals(0, releases)
                    assertEquals(1, receipt[48].toInt())
                    assertEquals(ProtocolSession.OK, session.drive(receipt, 1, 1).status)
                }
                9 -> {
                    val receipt = pump.complete(output)
                    assertEquals(1, releases)
                    assertEquals(ProtocolSession.OK, session.drive(receipt, 1, 1).status)
                }
            }
        }
        assertEquals(1, sends)
        assertEquals(1, releases)
        assertEquals(10, session.getSnapshot().phase)
        session.close()
    }

    @Test fun nativeInspectorFramesAndRoutesSharedRecords() = runBlocking {
        val record = vector("framingRecordHex")
        val hint = ProtocolSession.inspectRecord(record, false)
        assertEquals(ProtocolSession.OK, hint.status)
        assertEquals(4, hint.kind)
        val owner = Any()
        val other = Any()
        val otherRecord = record.copyOf().also { it[8] = (it[8].toInt() xor 1).toByte() }
        val unrelated = record.copyOf().also { it[8] = (it[8].toInt() xor 2).toByte() }
        val routes = ProtocolRecordRoutes<Any>(2)
        routes.register(hint.contextAlias(), owner)
        routes.register(ProtocolSession.inspectRecord(otherRecord, false).contextAlias(), other)
        val reader = ProtocolRecordReader(TransportDeliveryMode.ByteStream, record.size, ::inspect)
        val records = reader.route(flowOf(record.copyOfRange(0, 11),
            record.copyOfRange(11, record.size) + unrelated + otherRecord), routes) {
            ProtocolSession.inspectRecord(it, false).contextAlias()
        }.toList()
        assertEquals(2, records.size)
        assertArrayEquals(record, records[0].second)
        assertSame(owner, records[0].first)
        assertArrayEquals(otherRecord, records[1].second)
        assertSame(other, records[1].first)
    }
}
