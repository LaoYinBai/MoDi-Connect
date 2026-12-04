package com.modi.connect.state

import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.IChannelFactory
import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.peers.PeerDirectorySnapshot
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.ProtocolSessionBinding
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.core.protocols.ProtocolSessionSnapshot
import com.modi.connect.core.sessions.SessionDirectorySnapshot
import com.modi.connect.core.trust.*
import com.modi.connect.peers.PeerDirectory
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.security.MessageDigest
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

class TrustCoreServiceAndRecoveryTest {
    private fun derivePublicKey(seed: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec("MoDi.Test.PublicKey.1".toByteArray(Charsets.UTF_8), "HmacSHA256"))
        return mac.doFinal(seed)
    }

    private fun initialPeerId(publicKey: ByteArray): ByteArray =
        MessageDigest.getInstance("SHA-256").digest(publicKey)

    private fun signWithPub(publicKey: ByteArray, message: ByteArray): ByteArray {
        val mac1 = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(publicKey, "HmacSHA256")) }
        val tag1 = mac1.doFinal(message)
        val mac2 = Mac.getInstance("HmacSHA256").apply { init(SecretKeySpec(publicKey, "HmacSHA256")) }
        val tag2 = mac2.doFinal(publicKey)
        return tag1 + tag2
    }

    private fun signDet(seed: ByteArray, message: ByteArray): ByteArray =
        signWithPub(derivePublicKey(seed), message)

    private fun verifyDet(publicKey: ByteArray, message: ByteArray, signature: ByteArray): Boolean =
        signature.size == 64 && MessageDigest.isEqual(signWithPub(publicKey, message), signature)

    private fun createIdentity(root: File, domainRoot: Boolean = false) =
        ProtectedLocalIdentity(root, { it.copyOf() }, { it.copyOf() }, ::derivePublicKey, ::signDet, trustDomainRoot = domainRoot)

    private fun openBound(
        root: File,
        device: ProtectedLocalIdentity = createIdentity(root),
        trustRoot: ProtectedLocalIdentity = createIdentity(root, domainRoot = true),
    ) = NextCoreStateStore.openBound(root, device, ::initialPeerId, trustRoot, ::verifyDet)

    private fun hex(byteVal: Int, count: Int): String =
        "%02x".format(byteVal and 0xff).repeat(count)

    private fun toHex(bytes: ByteArray): String =
        bytes.joinToString("") { "%02x".format(it) }

    @Test fun rememberedIsNotAuthenticatedAndDiscoveryNeverSwapsPeerIdOrMutatesTrustedGrants() {
        val root = Files.createTempDirectory("modi-kt-trust-sep-").toFile()
        val otherA = Files.createTempDirectory("modi-kt-peer-a-").toFile()
        val otherB = Files.createTempDirectory("modi-kt-peer-b-").toFile()
        try {
            val devLocal = createIdentity(root)
            val rootLocal = createIdentity(root, domainRoot = true)
            val pubA = createIdentity(otherA).initialize()
            val peerAHex = toHex(initialPeerId(pubA))
            val peerA = PeerId.parse(peerAHex)

            val pubB = createIdentity(otherB).initialize()
            val peerB = PeerId.parse(toHex(initialPeerId(pubB)))

            openBound(root, devLocal, rootLocal).use { store ->
                val domain = store.createFirstTrustDomain()
                val peers = PeerDirectory(StatePeerMemoryStore(store))
                TrustDomainService(
                    store = store,
                    protocolSessions = { emptyList() },
                    sessionTopology = { SessionDirectorySnapshot(emptyList()) },
                    peerDirectory = peers::getSnapshot,
                    derivePublicKey = ::derivePublicKey,
                    signWithSeed = ::signDet,
                ).use { service ->
                    // RememberedIsNotAuthenticated
                    peers.rememberPeer(peerB, "Shared Display Name")
                    val afterRemember = service.getSnapshot()
                    assertTrue(peerB in afterRemember.rememberedPeers)
                    assertTrue(afterRemember.trustedGrants.isEmpty())
                    assertTrue(afterRemember.activeSessions.isEmpty())

                    // Enroll Peer A
                    val admissionA = StoredAdmission(
                        hex(0x11, 16), hex(0x12, 16), store.getSnapshot().localPeer, peerAHex, 1,
                        toHex(pubA), hex(0x13, 32), hex(0x14, 32), hex(0x15, 16),
                        1, "f".repeat(16), hex(0x00, 32), false,
                    )
                    val rootSigA = rootLocal.sign(rootLocal.readPublicKey(), store.getDomainEnrollmentMessage(admissionA))
                    store.confirmLongTermAdmission(store.stageDomainAdmission(admissionA, rootSigA))
                    peers.rememberPeer(peerA, "Shared Display Name")

                    val provider = TransportProviderId.parse("transport.lan")
                    val caller = PluginInstanceId.new()
                    peers.openSource(provider).use { source ->
                        source.observe("slot-a", 1, TransportEndpoint.parse("udp:192.168.1.10:51485"), "Shared Display Name", peerA)
                        val obsA = peers.getSnapshot().observations.single { it.claimedPeer == peerA }.id
                        source.observe("slot-spoof", 1, TransportEndpoint.parse("udp:192.168.1.99:51485"), "Shared Display Name", peerB)
                        val confirmId = peers.confirmTarget(caller, obsA)
                        val confirmedTarget = peers.getSnapshot().targets.single { it.confirmationId == confirmId }
                        assertEquals(peerA, confirmedTarget.expectedPeer)

                        source.observe("slot-a", 2, TransportEndpoint.parse("udp:192.168.1.44:51485"), "Shared Display Name", peerA)
                        assertEquals(peerA, peers.getSnapshot().targets.single { it.confirmationId == confirmId }.expectedPeer)
                        val during = service.getSnapshot()
                        assertEquals(2, during.observedCandidates.size)
                        assertEquals(peerA, during.trustedGrants.single().peerId)
                        assertTrue(during.activeSessions.isEmpty())
                    }

                    val afterLoss = service.getSnapshot()
                    assertTrue(afterLoss.observedCandidates.isEmpty())
                    assertEquals(peerA, afterLoss.trustedGrants.single().peerId)
                    assertEquals(domain.id, afterLoss.domain!!.domainId)
                }
            }
        } finally {
            root.deleteRecursively(); otherA.deleteRecursively(); otherB.deleteRecursively()
        }
    }

    @Test fun noTransitiveTrustByDefaultAndCorruptedIdentityRetention() {
        val rootA = Files.createTempDirectory("modi-kt-dom-a-").toFile()
        val dirIssuer = Files.createTempDirectory("modi-kt-issuer-").toFile()
        val dirLeaf = Files.createTempDirectory("modi-kt-leaf-").toFile()
        val dirTransitive = Files.createTempDirectory("modi-kt-trans-").toFile()
        try {
            val localDev = createIdentity(rootA)
            val localRoot = createIdentity(rootA, domainRoot = true)
            openBound(rootA, localDev, localRoot).use { storeA ->
                storeA.createFirstTrustDomain()
                val issuerPub = createIdentity(dirIssuer).initialize()
                val issuerPeer = toHex(initialPeerId(issuerPub))
                val leafPub = createIdentity(dirLeaf).initialize()
                val leafPeer = toHex(initialPeerId(leafPub))
                val transitivePub = createIdentity(dirTransitive).initialize()
                val transitivePeer = toHex(initialPeerId(transitivePub))

                val admIssuer = StoredAdmission(
                    hex(0x21, 16), hex(0x22, 16), storeA.getSnapshot().localPeer, issuerPeer, 1,
                    toHex(issuerPub), hex(0x23, 32), hex(0x24, 32), hex(0x25, 16),
                    1, "f".repeat(16), hex(0x00, 32), false,
                )
                val issuerEntry = storeA.stageDomainAdmission(
                    admIssuer,
                    localRoot.sign(localRoot.readPublicKey(), storeA.getDomainEnrollmentMessage(admIssuer)),
                )
                storeA.confirmLongTermAdmission(issuerEntry)

                val admLeaf = admIssuer.copy(
                    instance = hex(0x31, 16),
                    logicalSession = hex(0x32, 16),
                    remotePeer = leafPeer,
                    publicKey = toHex(leafPub),
                    authorization = hex(0x35, 16),
                )
                val leafIssuerSig = signWithPub(issuerPub, storeA.getDomainEnrollmentMessage(admLeaf))
                assertThrows(IllegalStateException::class.java) { storeA.stageDomainAdmission(admLeaf, leafIssuerSig) }

                val leafRootSig = localRoot.sign(localRoot.readPublicKey(), storeA.getDomainDelegationMessage(admLeaf, issuerPub))
                val leafEntry = storeA.stageDelegatedDomainAdmission(admLeaf, issuerPub, leafRootSig, leafIssuerSig)
                storeA.confirmLongTermAdmission(leafEntry)

                // NoTransitiveTrustByDefault: delegated peer C cannot delegate to D!
                val admTransitive = admIssuer.copy(
                    instance = hex(0x41, 16),
                    logicalSession = hex(0x42, 16),
                    remotePeer = transitivePeer,
                    publicKey = toHex(transitivePub),
                    authorization = hex(0x45, 16),
                )
                assertThrows(IllegalStateException::class.java) { storeA.getDomainDelegationMessage(admTransitive, leafPub) }
            }

            // Corrupt existing identity.bin on disk -> OpenBoundOrDiagnostic preserves bytes untouched and reports DiagnosticCorrupted!
            val identityFile = File(rootA, "nextcore2/identity.bin")
            val corruptedBytes = "MDI1corrupted-identity-material-never-overwrite".toByteArray(Charsets.UTF_8)
            identityFile.writeBytes(corruptedBytes)

            val (diagService, diagStore) = TrustDomainService.openBoundOrDiagnostic(
                rootA, localDev, ::initialPeerId, localRoot, ::verifyDet, ::derivePublicKey, ::signDet,
            )
            diagService.use {
                assertNull(diagStore)
                assertArrayEquals(corruptedBytes, identityFile.readBytes())
                val snap = it.getSnapshot()
                assertEquals(TrustProfileHealthState.DiagnosticCorrupted, snap.health)
                assertNotNull(snap.diagnosticCode)
                assertTrue(snap.trustedGrants.isEmpty())
                assertThrows(IllegalStateException::class.java) { it.initializeFirstTrustDomain() }
                assertArrayEquals(corruptedBytes, identityFile.readBytes())
            }
        } finally {
            rootA.deleteRecursively(); dirIssuer.deleteRecursively(); dirLeaf.deleteRecursively(); dirTransitive.deleteRecursively()
        }
    }

    @Test fun configurationImportDoesNotGrantAuthorityAndNonExportableKeyIsNotClonedAndConsentedTransferWorks() = runBlocking {
        val adminDir = Files.createTempDirectory("modi-kt-admin-").toFile()
        val oldPhoneDir = Files.createTempDirectory("modi-kt-old-").toFile()
        val newPhoneDir = Files.createTempDirectory("modi-kt-new-").toFile()
        val nonAdminDir = Files.createTempDirectory("modi-kt-nonadmin-").toFile()
        try {
            val adminDev = createIdentity(adminDir)
            val adminRoot = createIdentity(adminDir, domainRoot = true)
            openBound(adminDir, adminDev, adminRoot).use { adminStore ->
                val domain = adminStore.createFirstTrustDomain()
                TrustDomainService(adminStore, derivePublicKey = ::derivePublicKey, signWithSeed = ::signDet).use { adminService ->
                    assertEquals(TrustBackupReminderState.PendingFirstBackup, adminService.getSnapshot().backupReminder.state)

                    val secret = "Vault-Passphrase-Never-Log-99!"
                    TrustSecretPassphrase.fromChars(secret.toCharArray()).use { pass ->
                        assertEquals("[REDACTED]", pass.toString())
                        assertThrows(IOException::class.java) { adminService.exportConfigurationBackup(pass, 10_000) }
                        val exported = adminService.exportConfigurationBackup(pass, TrustPassphraseBackup.minKdfIterations)
                        assertEquals(TrustBackupReminderState.Completed, adminService.getSnapshot().backupReminder.state)
                        assertFalse(String(exported, Charsets.UTF_8).contains(secret))

                        val wrongSecret = "Wrong-Secret-Do-Not-Leak!"
                        TrustSecretPassphrase.fromChars(wrongSecret.toCharArray()).use { wrong ->
                            val err = assertThrows(IOException::class.java) { adminService.verifyConfigurationBackup(exported, wrong) }
                            assertFalse(err.message.orEmpty().contains(secret))
                            assertFalse(err.message.orEmpty().contains(wrongSecret))
                        }

                        // ConfigurationImportDoesNotGrantAuthority
                        NextCoreStateStore.open(nonAdminDir).use { nonAdminStore ->
                            TrustDomainService(nonAdminStore).use { nonAdminService ->
                                assertFalse(nonAdminService.getRecoverability().localIsDomainAdmin)
                                assertThrows(IllegalStateException::class.java) {
                                    nonAdminService.stageConfigurationBackupImport(exported, pass)
                                }
                                assertFalse(nonAdminService.getRecoverability().localIsDomainAdmin)
                                assertTrue(nonAdminService.getSnapshot().trustedGrants.isEmpty())
                            }
                        }

                        // NonExportableKeyIsNotCloned
                        val bundleV1 = adminService.registerOrRotateRecoveryBundle(pass, TrustPassphraseBackup.minKdfIterations)
                        val bundleV2 = adminService.registerOrRotateRecoveryBundle(pass, TrustPassphraseBackup.minKdfIterations)
                        assertEquals(2L, bundleV2.descriptor.recoveryRevision)

                        val oldPub = createIdentity(oldPhoneDir).initialize()
                        val newPub = createIdentity(newPhoneDir).initialize()
                        assertFalse(oldPub.contentEquals(newPub))
                        val newPeer = PeerId.parse(toHex(initialPeerId(newPub)))
                        val localPeer = PeerId.parse(adminStore.getSnapshot().localPeer)

                        val claim = TrustPreparedRecoveryClaim(
                            hex(0x71, 16), hex(0x72, 16), localPeer, newPeer, 1,
                            toHex(newPub), hex(0x73, 32), hex(0x74, 32), hex(0x75, 16),
                            1, "f".repeat(16), hex(0x00, 32),
                        )
                        assertThrows(IOException::class.java) {
                            adminService.authorizeNewBoundKeyWithRecoveryBundle(bundleV1.copyEncryptedEnvelope(), pass, claim)
                        }
                        val grant = adminService.authorizeNewBoundKeyWithRecoveryBundle(bundleV2.copyEncryptedEnvelope(), pass, claim)
                        assertEquals(newPeer, grant.peerId)
                        assertEquals(toHex(newPub), grant.publicKeyHex)
                        assertNotEquals(toHex(oldPub), grant.publicKeyHex)

                        // Stage/diff preserves local revocations
                        val revokedPeer = PeerId.parse(hex(0x88, 32))
                        adminStore.revoke(revokedPeer)
                        val remoteSnap = TrustConfigurationSnapshot(
                            1, newPeer.value, 9, domain,
                            listOf(
                                TrustConfigurationPeer(revokedPeer.value, 1, hex(0x89, 32), "Revoked"),
                                TrustConfigurationPeer(hex(0x8a, 32), 1, hex(0x8b, 32), "Candidate"),
                            ),
                            listOf(TrustConfigurationGrant(revokedPeer.value, domain.authorityPeer, 1, hex(0x00, 32))),
                            emptyList(),
                        )
                        val remoteEnvelope = TrustPassphraseBackup.wrapWithPassphrase(
                            TrustTransferPayloadKind.ConfigurationBackup,
                            pass,
                            TrustPassphraseBackup.minKdfIterations,
                        ) { derived ->
                            TrustConfigurationBackup.seal(remoteSnap, derived) { msg ->
                                adminRoot.sign(adminRoot.readPublicKey(), msg)
                            }
                        }
                        val staged = adminService.stageConfigurationBackupImport(remoteEnvelope, pass)
                        assertTrue(revokedPeer in staged.diff.preservedLocalRevocations)
                        assertTrue(revokedPeer in staged.diff.conflictingPeers)
                        assertFalse(revokedPeer in staged.diff.pendingReviewPeers)
                        val committed = adminService.commitConfigurationBackupImport(staged)
                        assertEquals(listOf(PeerId.parse(hex(0x8a, 32))), committed.pendingPeers)
                        assertTrue(revokedPeer in adminService.getSnapshot().revokedPeers)

                        // CO17 explicit-consent encrypted transfer over IChannelFactory
                        val sessionId = SessionId.parse("session-co17")
                        val pipe = InMemoryChannelFactory(sessionId)
                        assertEquals(0, pipe.opened)
                        assertThrows(IllegalStateException::class.java) {
                            runBlocking {
                                adminService.receiveEncryptedBackup(pipe, TrustTransferPayloadKind.ConfigurationBackup, userAcceptedReceive = false)
                            }
                        }
                        val consent = adminService.authorizeCrossDeviceTransfer(sessionId, TrustTransferPayloadKind.ConfigurationBackup)
                        adminService.sendEncryptedBackup(pipe, consent, exported)
                        val received = adminService.receiveEncryptedBackup(pipe, TrustTransferPayloadKind.ConfigurationBackup, userAcceptedReceive = true)
                        assertArrayEquals(exported, received)
                    }
                }
            }
        } finally {
            adminDir.deleteRecursively(); oldPhoneDir.deleteRecursively(); newPhoneDir.deleteRecursively(); nonAdminDir.deleteRecursively()
        }
    }

    @Test fun newDomainDoesNotInheritOldRightsAndDomainResetRollsBackAtomicallyOnFailure() {
        val targetDir = Files.createTempDirectory("modi-kt-reset-target-").toFile()
        val otherADir = Files.createTempDirectory("modi-kt-reset-othera-").toFile()
        val memberDir = Files.createTempDirectory("modi-kt-reset-member-").toFile()
        try {
            val targetDev = createIdentity(targetDir)
            val targetRoot = createIdentity(targetDir, domainRoot = true)
            val otherADev = createIdentity(otherADir)
            val otherARoot = createIdentity(otherADir, domainRoot = true)
            val memberPub = createIdentity(memberDir).initialize()
            val memberHex = toHex(initialPeerId(memberPub))

            openBound(targetDir, targetDev, targetRoot).use { targetStore ->
                openBound(otherADir, otherADev, otherARoot).use { otherAStore ->
                    val domainA = targetStore.createFirstTrustDomain()
                    val otherADomain = otherAStore.createFirstTrustDomain()

                    val admInA = StoredAdmission(
                        hex(0x91, 16), hex(0x92, 16), targetStore.getSnapshot().localPeer, memberHex, 1,
                        toHex(memberPub), hex(0x93, 32), hex(0x94, 32), hex(0x95, 16),
                        1, "f".repeat(16), hex(0x00, 32), false,
                    )
                    targetStore.confirmLongTermAdmission(
                        targetStore.stageDomainAdmission(admInA, targetRoot.sign(targetRoot.readPublicKey(), targetStore.getDomainEnrollmentMessage(admInA)))
                    )
                    val admOnOtherA = admInA.copy(localPeer = otherAStore.getSnapshot().localPeer, instance = hex(0x96, 16), authorization = hex(0x97, 16))
                    otherAStore.confirmLongTermAdmission(
                        otherAStore.stageDomainAdmission(admOnOtherA, otherARoot.sign(otherARoot.readPublicKey(), otherAStore.getDomainEnrollmentMessage(admOnOtherA)))
                    )

                    val liveSessions = mutableListOf<ProtocolSessionSnapshot>()
                    TrustDomainService(
                        targetStore,
                        protocolSessions = { liveSessions },
                        derivePublicKey = ::derivePublicKey,
                        signWithSeed = ::signDet,
                    ).use { targetService ->
                        TrustSecretPassphrase.fromChars("Old-Paper-Secret-Domain-A!".toCharArray()).use { passA ->
                            val oldBundleA = targetService.registerOrRotateRecoveryBundle(passA, TrustPassphraseBackup.minKdfIterations)
                            val oldConfigA = targetService.exportConfigurationBackup(passA, TrustPassphraseBackup.minKdfIterations)

                            // Active session blocks reset
                            liveSessions.add(
                                ProtocolSessionSnapshot(
                                    ProtocolSessionBinding(
                                        PeerId.parse(targetStore.getSnapshot().localPeer),
                                        PeerId.parse(memberHex),
                                        SessionId.parse("live-s1"),
                                        ConnectionId.new(),
                                        ExecutionGeneration.from(1),
                                    ),
                                    ProtocolSessionPhase.Authenticated,
                                    emptyList(),
                                )
                            )
                            val blocked = targetService.prepareLeaveOldDomainConfirmation(domainA.id)
                            assertThrows(IllegalStateException::class.java) {
                                targetService.leaveOldDomainAndInitializeNewDomain(blocked)
                            }
                            liveSessions.clear()

                            // Mid-flight failure on state.json.new rolls back atomically
                            val obstruction = File(targetDir, "nextcore2/state.json.new")
                            obstruction.mkdirs()
                            try {
                                val failConfirm = targetService.prepareLeaveOldDomainConfirmation(domainA.id)
                                assertThrows(IOException::class.java) {
                                    targetService.leaveOldDomainAndInitializeNewDomain(failConfirm)
                                }
                            } finally {
                                obstruction.deleteRecursively()
                            }
                            assertEquals(domainA.id, targetService.getSnapshot().domain!!.domainId)
                            assertEquals(1, targetService.getSnapshot().trustedGrants.size)

                            // Clean LeaveOldDomainAndInitializeNewDomain -> NewDomainDoesNotInheritOldRights
                            val confirm = targetService.prepareLeaveOldDomainConfirmation(domainA.id)
                            val domainB = targetService.leaveOldDomainAndInitializeNewDomain(confirm)
                            assertNotEquals(domainA.id, domainB.domainId)
                            assertNotEquals(domainA.publicKey, domainB.rootPublicKeyHex)
                            assertTrue(targetService.getSnapshot().trustedGrants.isEmpty())
                            assertFalse(targetService.getRecoverability().hasActiveRecoveryAuthority)

                            // Domain B root cannot authorize in otherAStore
                            val forged = admOnOtherA.copy(instance = hex(0x98, 16), authorization = hex(0x99, 16), grantRevision = 2)
                            val signedByB = targetRoot.sign(targetRoot.readPublicKey(), otherAStore.getDomainEnrollmentMessage(forged))
                            assertThrows(IllegalStateException::class.java) { otherAStore.stageDomainAdmission(forged, signedByB) }

                            // Old A paper code & config backup rejected in B
                            val claimInB = TrustPreparedRecoveryClaim(
                                hex(0xa1, 16), hex(0xa2, 16),
                                PeerId.parse(targetStore.getSnapshot().localPeer), PeerId.parse(memberHex), 1,
                                toHex(memberPub), hex(0xa3, 32), hex(0xa4, 32), hex(0xa5, 16),
                                1, "f".repeat(16), hex(0x00, 32),
                            )
                            assertThrows(IllegalStateException::class.java) {
                                targetService.authorizeNewBoundKeyWithRecoveryBundle(oldBundleA.copyEncryptedEnvelope(), passA, claimInB)
                            }
                            assertThrows(IOException::class.java) {
                                targetService.verifyConfigurationBackup(oldConfigA, passA)
                            }

                            // Other A device not wiped
                            assertEquals(otherADomain.id, otherAStore.getSnapshot().trustDomain!!.id)
                            assertEquals(1, otherAStore.getSnapshot().admissions!!.count { it.confirmed && it.remotePeer == memberHex })
                        }
                    }
                }
            }
        } finally {
            targetDir.deleteRecursively(); otherADir.deleteRecursively(); memberDir.deleteRecursively()
        }
    }

    private class InMemoryChannelFactory(private val sid: SessionId) : IChannelFactory {
        private val wire = Channel<ByteArray>(Channel.UNLIMITED)
        var opened = 0

        override suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease {
            opened++
            val owner = BusinessInstanceId.new()
            return object : IChannelLease {
                override val ownerId: BusinessInstanceId get() = owner
                override val sessionId: SessionId get() = sid
                override val channelId: ChannelId get() = channel
                override val generation: ExecutionGeneration get() = ExecutionGeneration.from(1)
                override suspend fun send(payload: ByteArray) { wire.send(payload.copyOf()) }
                override fun receive(): Flow<ByteArray> = wire.receiveAsFlow()
                override suspend fun release() = Unit
            }
        }

        override suspend fun openMessages(
            channel: ChannelId,
            purpose: CapabilityId,
            direction: ChannelFlowDirection,
        ): com.modi.connect.core.channels.IChannelMessageLease = throw UnsupportedOperationException()
    }
}
