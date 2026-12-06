package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.core.peers.PeerTrustState
import com.modi.connect.core.connectivity.TransportEndpoint
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.nio.file.Files

class NextCoreStateStoreTest {
    @Test fun olderBackupFromTheSameRemoteSourceCannotReplaceThePendingReview() = withRoot { dir ->
        // The isolated fixture exercises state ordering with a deterministic signing callback.
        fun digest(algorithm: String, bytes: ByteArray) = java.security.MessageDigest.getInstance(algorithm).digest(bytes)
        fun identity(domainRoot: Boolean = false) = ProtectedLocalIdentity(dir, ByteArray::copyOf, ByteArray::copyOf,
            { digest("SHA-256", it) }, { _, message -> digest("SHA-512", message) }, trustDomainRoot = domainRoot)
        val root = identity(domainRoot = true)
        fun open() = NextCoreStateStore.openBound(dir, identity(), { digest("SHA-256", it) }, root,
            { _, message, signature -> digest("SHA-512", message).contentEquals(signature) })
        val key = ByteArray(32).also(java.security.SecureRandom()::nextBytes)
        fun seal(snapshot: TrustConfigurationSnapshot) =
            TrustConfigurationBackup.seal(snapshot, key) { root.sign(root.readPublicKey(), it) }
        val remote = open().use { store ->
            store.createFirstTrustDomain()
            val snapshot = store.captureTrustConfiguration().copy(sourcePeer = "a".repeat(64), sourceRevision = 12)
            store.commitTrustConfigurationImport(store.stageTrustConfigurationImport(seal(snapshot), key))
            snapshot
        }
        open().use { reopened ->
            val older = remote.copy(sourceRevision = 11)
            assertEquals(TrustImportDisposition.StaleSource, reopened.previewTrustConfiguration(older).disposition)
            assertThrows(IllegalStateException::class.java) { reopened.stageTrustConfigurationImport(seal(older), key) }
            assertEquals(12L, reopened.getSnapshot().pendingTrustImport?.sourceRevision)
            assertEquals(TrustImportDisposition.PendingVerification,
                reopened.previewTrustConfiguration(older.copy(sourcePeer = "b".repeat(64))).disposition)
        }
    }

    @Test fun pakeVerifierIsProtectedBoundToTheProfileAndWipedAfterUse() = withRoot { root ->
        val key = javax.crypto.KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        fun seal(input: ByteArray): ByteArray {
            val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding").apply { init(javax.crypto.Cipher.ENCRYPT_MODE, key) }
            return cipher.iv + cipher.doFinal(input)
        }
        fun unseal(input: ByteArray): ByteArray = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding").run {
            init(javax.crypto.Cipher.DECRYPT_MODE, key, javax.crypto.spec.GCMParameterSpec(128, input, 0, 12))
            doFinal(input, 12, input.size - 12)
        }
        val registration = "1".repeat(32)
        val parameters = "5".repeat(64)
        val attempt = "2".repeat(32)
        val record = ByteArray(97) { 0x67 }
        val sourceRoot = File(root, "source")
        val path = File(sourceRoot, "nextcore2/verifier-$registration.bin")
        NextCoreStateStore.open(sourceRoot).use { source ->
            source.storePakeVerifierRecord(registration, parameters, record, ::seal)
            assertThrows(java.io.IOException::class.java) { source.storePakeVerifierRecord(registration, parameters, record, ::seal) }
            val ciphertext = path.readBytes()
            assertTrue((0..ciphertext.size - record.size).none { ciphertext.copyOfRange(it, it + record.size).contentEquals(record) })
            assertFalse(source.withPakeVerifierRecord(registration, parameters, "3".repeat(32), attempt, 1_001, ::unseal) { error("Unexpected material") })
            val window = source.beginPakeVerification(registration, 1_000, 1_100, 1)
            var borrowed = ByteArray(0)
            assertTrue(source.withPakeVerifierRecord(registration, parameters, window, attempt, 1_001, ::unseal) {
                assertArrayEquals(record, it)
                borrowed = it
            })
            assertArrayEquals(ByteArray(97), borrowed)
            assertFalse(source.withPakeVerifierRecord(registration, parameters, window, "4".repeat(32), 1_002, ::unseal) { error("Unexpected material") })
            val renewed = source.beginPakeVerification(registration, 1_100, 1_200, 1)
            assertThrows(java.io.IOException::class.java) {
                source.withPakeVerifierRecord(registration, "6".repeat(64), renewed, "4".repeat(32), 1_101, ::unseal) { error("Unexpected material") }
            }
        }
        val destination = File(root, "other")
        NextCoreStateStore.open(destination).use { target ->
            path.copyTo(File(destination, "nextcore2/${path.name}"))
            val foreign = target.beginPakeVerification(registration, 1_000, 1_100, 1)
            assertThrows(java.io.IOException::class.java) {
                target.withPakeVerifierRecord(registration, parameters, foreign, attempt, 1_001, ::unseal) { error("Unexpected material") }
            }
        }
    }

    @Test fun pakeBudgetIsScopedToRegistrationAndSurvivesRestart() = withRoot { root ->
        fun id(digit: String) = digit.repeat(32)
        val registration = id("1")
        val other = id("2")
        val old = NextCoreStateStore.open(root).use { store ->
            assertFalse(store.tryReservePakeAttempt(registration, id("9"), id("3"), 1_000))
            val active = store.beginPakeVerification(registration, 1_000, 1_100, 2)
            val independent = store.beginPakeVerification(other, 1_000, 1_100, 1)
            assertTrue(store.tryReservePakeAttempt(registration, active, id("3"), 1_001))
            assertFalse(store.tryReservePakeAttempt(registration, active, id("3"), 1_002))
            assertTrue(store.tryReservePakeAttempt(other, independent, id("3"), 1_002))
            assertThrows(IllegalStateException::class.java) { store.beginPakeVerification(registration, 1_003, 1_200, 2) }
            active
        }
        NextCoreStateStore.open(root).use { store ->
            assertTrue(store.tryReservePakeAttempt(registration, old, id("4"), 1_004))
            assertFalse(store.tryReservePakeAttempt(registration, old, id("5"), 1_005))
            assertFalse(store.tryReservePakeAttempt(registration, old, id("5"), 1_100))
            assertThrows(IllegalStateException::class.java) { store.beginPakeVerification(registration, 1_099, 1_120, 1) }
            val renewed = store.beginPakeVerification(registration, 1_100, 1_200, 1)
            assertNotEquals(old, renewed)
            assertFalse(store.tryReservePakeAttempt(registration, old, id("5"), 1_101))
            assertTrue(store.tryReservePakeAttempt(registration, renewed, id("5"), 1_101))
        }
    }

    @Test fun qrConsumptionHasOneOwnerAndPreservesTheOutcomeOnReopen() = withRoot { root ->
        val first = QrInvitationUse("1".repeat(32), "2".repeat(64), "3".repeat(32), "4".repeat(64), 1, 1_120)
        val other = first.copy(verifiedPeer = "5".repeat(64), attempt = "6".repeat(32), bindingDigest = "7".repeat(64))
        val firstAccepted = NextCoreStateStore.open(root).use { store ->
            val pool = java.util.concurrent.Executors.newFixedThreadPool(2)
            try {
                val a = pool.submit<Boolean> { store.tryConsumeQrInvitation(first, 1_100) }
                val b = pool.submit<Boolean> { store.tryConsumeQrInvitation(other, 1_100) }
                val won = a.get()
                assertNotEquals(won, b.get())
                won
            } finally { pool.shutdown() }
        }
        val (accepted, denied) = if (firstAccepted) first to other else other to first
        NextCoreStateStore.open(root).use { store ->
            assertTrue(store.tryConsumeQrInvitation(accepted, 1_105))
            assertFalse(store.tryConsumeQrInvitation(denied, 1_105))
            assertFalse(store.tryConsumeQrInvitation(accepted.copy(mode = 2), 1_105))
            assertFalse(store.tryConsumeQrInvitation(accepted, 1_120))
            val next = accepted.copy(invitationId = "8".repeat(32), expiresAt = 1_240)
            assertTrue(store.tryConsumeQrInvitation(next, 1_121))
            assertFalse(store.tryConsumeQrInvitation(accepted, 1_105))
            store.revoke(PeerId.parse(next.verifiedPeer))
            assertFalse(store.tryConsumeQrInvitation(next, 1_122))
            assertNull(store.getSnapshot().admissions)
        }
    }

    @Test fun `stale recovery worker cannot charge an explicitly replaced cycle`() = withRoot { root ->
        val peer = PeerId.parse("remote")
        val provider = TransportProviderId.parse("transport.lan")
        NextCoreStateStore.open(root).use { store ->
            store.remember(peer, null)
            val old = store.beginManualRecovery("connection.primary", peer, provider)
            val current = store.beginManualRecovery("connection.primary", peer, provider)
            assertNotEquals(old, current)
            assertNull(store.tryReserveAttempt("connection.primary", old))
            assertEquals(0, store.getSnapshot().recoveries.single().attempts)
            assertNotNull(store.tryReserveAttempt("connection.primary", current))
        }
    }

    @Test fun `cleanup block survives restart without consuming another scope`() = withRoot { root ->
        val peer = PeerId.parse("remote"); val provider = TransportProviderId.parse("transport.lan")
        NextCoreStateStore.open(root).use { store ->
            store.remember(peer, null); store.beginManualRecovery("connection.audio", peer, provider); store.beginManualRecovery("connection.file", peer, provider)
            store.blockRecoveryForCleanup("connection.audio"); assertNull(store.tryReserveAttempt("connection.audio")); assertNotNull(store.tryReserveAttempt("connection.file"))
        }
        NextCoreStateStore.open(root).use { store ->
            assertNull(store.tryReserveAttempt("connection.audio")); assertEquals(RecoveryPhase.CleanupBlocked, store.getSnapshot().recoveries.single { it.scope == "connection.audio" }.phase)
            store.stopRecovery("connection.audio"); store.revoke(peer); store.remember(peer, null)
            assertThrows(IllegalStateException::class.java) { store.beginManualRecovery("connection.audio", peer, provider) }
            assertEquals(1, store.getSnapshot().recoveries.single { it.scope == "connection.file" }.attempts)
        }
    }
    @Test fun `peer commands persist and rediscovery never grants revoked trust`() = withRoot { root ->
        val peer = PeerId.parse("remote")
        NextCoreStateStore.open(root).use { store ->
            val directory = PeerDirectory(StatePeerMemoryStore(store)); directory.rememberPeer(peer, "Phone")
            store.beginManualRecovery("connection.primary", peer, TransportProviderId.parse("transport.lan")); directory.revokePeer(peer)
            assertEquals(RecoveryPhase.Revoked, store.getSnapshot().recoveries.single().phase)
            directory.rememberPeer(peer, "Late observation")
            assertEquals("Phone", store.getSnapshot().peers.single().alias)
            assertThrows(IllegalStateException::class.java) {
                store.beginManualRecovery("connection.new", peer, TransportProviderId.parse("transport.lan"))
            }
            directory.openSource(TransportProviderId.parse("transport.lan")).use { source -> source.observe("one", 1, TransportEndpoint.parse("opaque:new-address"), "Phone", peer) }
            assertEquals(PeerTrustState.Revoked, directory.getSnapshot().peers.single().trust); directory.close()
        }
        NextCoreStateStore.open(root).use { store ->
            val facts = PeerDirectory(StatePeerMemoryStore(store)).getSnapshot(); assertEquals(PeerTrustState.Revoked, facts.peers.single().trust)
            assertTrue(facts.observations.isEmpty()); assertTrue(facts.targets.isEmpty())
        }
    }
    @Test fun `failed policy commit never publishes false in memory revocation`() = withRoot { root ->
        NextCoreStateStore.open(root).use { store ->
            val directory = PeerDirectory(StatePeerMemoryStore(store)); val peer = PeerId.parse("remote"); directory.rememberPeer(peer, "Phone")
            check(File(root, "nextcore2/state.json.new").mkdir()); assertTrue(runCatching { directory.revokePeer(peer) }.isFailure)
            assertThrows(IllegalStateException::class.java) { directory.getSnapshot() }
        }
    }
    @Test fun `success ends cycle and old process token has no authority`() = withRoot { root ->
        val peer = PeerId.parse("remote"); val provider = TransportProviderId.parse("transport.lan")
        val old = NextCoreStateStore.open(root).use { store -> store.remember(peer, "Phone"); store.beginManualRecovery("connection.primary", peer, provider); store.tryReserveAttempt("connection.primary")!! }
        NextCoreStateStore.open(root).use { store ->
            val current = store.tryReserveAttempt("connection.primary")!!; assertThrows(IllegalStateException::class.java) { store.completeAttempt(old, true) }
            store.completeAttempt(current, true); assertNull(store.tryReserveAttempt("connection.primary")); assertFalse(store.tryClaimExhaustedNotification("connection.primary"))
        }
    }
    @Test fun `interrupted initial commit preserves identity and committed file wins later stage`() = withRoot { root ->
        val original = NextCoreStateStore.open(root).use { it.getSnapshot().localPeer }
        val file = File(root, "nextcore2/state.json"); val temporary = File(file.path + ".new")
        Files.move(file.toPath(), temporary.toPath()); NextCoreStateStore.open(root).use { assertEquals(original, it.getSnapshot().localPeer) }
        val valid = file.readText(); temporary.writeText(valid.replace(original, "uncommitted-other-identity"))
        NextCoreStateStore.open(root).use { assertEquals(original, it.getSnapshot().localPeer) }; assertFalse(temporary.exists())
    }
    @Test fun `malformed fields cannot default to trust or reset notification state`() = withRoot { root ->
        NextCoreStateStore.open(root).use { it.remember(PeerId.parse("remote"), "Phone") }
        val file = File(root, "nextcore2/state.json"); val valid = file.readText()
        val invalid = listOf(valid.replace("\"policy\":\"Remembered\"", "\"unknown\":\"Remembered\""),
            valid.replace("\"revision\":2", "\"revision\":2,\"revision\":2"), valid.replace("\"revision\":2", "\"revision\":2.0"),
            valid.replace("\"peers\":[{", "\"peers\":[null,{"), valid.replace("\"policy\":\"Remembered\"", "\"policy\":0"))
        invalid.forEach { raw -> assertNotEquals(valid, raw); file.writeText(raw); assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure); assertEquals(raw, file.readText()) }
        file.writeText(valid); NextCoreStateStore.open(root).use { assertEquals(1, it.getSnapshot().peers.size) }
    }
    @Test fun `identity persists without importing legacy or live activity`() = withRoot { root ->
        File(root, "paired-device.json").writeText("legacy remains untouched")
        val identity = NextCoreStateStore.open(root).use { assertTrue(it.getSnapshot().peers.isEmpty()); it.getSnapshot().localPeer }
        NextCoreStateStore.open(root).use { assertEquals(identity, it.getSnapshot().localPeer) }
        assertEquals("legacy remains untouched", File(root, "paired-device.json").readText())
        val raw = File(root, "nextcore2/state.json").readText().lowercase(); assertFalse(raw.contains("session")); assertFalse(raw.contains("running"))
    }
    @Test fun `corrupt unknown or missing existing identity never silently regenerates`() = withRoot { root ->
        NextCoreStateStore.open(root).close(); val file = File(root, "nextcore2/state.json"); val valid = file.readText()
        file.writeText("{bad json"); assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure); assertEquals("{bad json", file.readText())
        file.writeText(valid.replace("\"schemaVersion\":1", "\"schemaVersion\":99")); assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure)
        check(file.delete()); assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure); assertFalse(file.exists())
    }
    @Test fun `attempt budget committed before work survives process restart and notification claim`() = withRoot { root ->
        for (attempt in 1..5) NextCoreStateStore.open(root).use { store ->
            if (attempt == 1) { store.remember(PeerId.parse("remote"), "Phone"); store.beginManualRecovery("connection.primary", PeerId.parse("remote"), TransportProviderId.parse("transport.lan")) }
            assertNotNull(store.tryReserveAttempt("connection.primary")); assertEquals(attempt, store.getSnapshot().recoveries.single().attempts)
        }
        NextCoreStateStore.open(root).use { store ->
            assertNull(store.tryReserveAttempt("connection.primary")); assertTrue(store.tryClaimExhaustedNotification("connection.primary")); assertFalse(store.tryClaimExhaustedNotification("connection.primary"))
        }
        NextCoreStateStore.open(root).use { assertFalse(it.tryClaimExhaustedNotification("connection.primary")) }
    }
    @Test fun `stop revocation and stale attempt cannot restart or complete another cycle`() = withRoot { root ->
        NextCoreStateStore.open(root).use { store ->
            val peer = PeerId.parse("remote"); val provider = TransportProviderId.parse("community.wan"); store.remember(peer, "Phone")
            store.beginManualRecovery("connection.primary", peer, provider); val old = store.tryReserveAttempt("connection.primary")!!
            store.stopRecovery("connection.primary"); assertNull(store.tryReserveAttempt("connection.primary"))
            store.beginManualRecovery("connection.primary", peer, provider); val current = store.tryReserveAttempt("connection.primary")!!
            assertThrows(IllegalStateException::class.java) { store.completeAttempt(old, true) }; store.revoke(peer)
            assertThrows(IllegalStateException::class.java) { store.completeAttempt(current, true) }; assertNull(store.tryReserveAttempt("connection.primary"))
            assertThrows(IllegalStateException::class.java) { store.beginManualRecovery("connection.primary", peer, provider) }
            store.remember(peer, "Phone"); assertNull(store.tryReserveAttempt("connection.primary"))
        }
    }
    @Test fun `exclusive owner and failed write preserve committed state`() = withRoot { root ->
        val revision = NextCoreStateStore.open(root).use { store ->
            val revision = store.getSnapshot().revision; assertTrue(runCatching { NextCoreStateStore.open(root) }.isFailure)
            val staging = File(root, "nextcore2/state.json.new"); check(staging.mkdir())
            assertTrue(runCatching { store.remember(PeerId.parse("remote"), "Phone") }.isFailure)
            assertThrows(IllegalStateException::class.java) { store.getSnapshot() }; revision
        }
        check(File(root, "nextcore2/state.json.new").delete())
        NextCoreStateStore.open(root).use { assertEquals(revision, it.getSnapshot().revision); assertTrue(it.getSnapshot().peers.isEmpty()) }
    }
    @Test fun `pending admission survives restart and only its live owner can confirm`() = withRoot { root ->
        val admission = sampleAdmission()
        val pending = NextCoreStateStore.open(root).use { store ->
            assertEquals(1, store.getSnapshot().schemaVersion)
            val entry = store.stageLongTermAdmission(admission)
            assertEquals(2, store.getSnapshot().schemaVersion)
            assertFalse(store.getSnapshot().admissions!!.single().confirmed)
            val revision = store.getSnapshot().revision
            store.stageLongTermAdmission(admission)
            assertEquals(revision, store.getSnapshot().revision)
            assertTrue(store.getSnapshot().peers.isEmpty())
            assertThrows(IllegalStateException::class.java) {
                store.stageLongTermAdmission(admission.copy(permissionDigest = hex('8')))
            }
            entry
        }
        NextCoreStateStore.open(root).use { reopened ->
            assertFalse(reopened.getSnapshot().admissions!!.single().confirmed)
            assertThrows(IllegalStateException::class.java) { reopened.confirmLongTermAdmission(pending) }
            assertThrows(IllegalStateException::class.java) { reopened.stageLongTermAdmission(admission) }
            val next = admission.copy(instance = hex('8', 32), logicalSession = hex('9', 32), authorization = hex('a', 32))
            reopened.confirmLongTermAdmission(reopened.stageLongTermAdmission(next))
            assertTrue(reopened.getSnapshot().admissions!!.single { it.instance == next.instance }.confirmed)
            assertTrue(reopened.getSnapshot().peers.isEmpty())
            assertThrows(IllegalStateException::class.java) {
                reopened.stageLongTermAdmission(next.copy(instance = hex('b', 32), authorization = hex('c', 32), publicKey = hex('d')))
            }
        }
    }

    @Test fun `revoking peer removes journal authority and refuses late confirmation`() = withRoot { root ->
        val staged = sampleAdmission()
        NextCoreStateStore.open(root).use { store ->
            val pending = store.stageLongTermAdmission(staged)
            store.revoke(PeerId.parse(staged.remotePeer))
            assertThrows(IllegalStateException::class.java) { store.confirmLongTermAdmission(pending) }
            assertTrue(store.getSnapshot().admissions!!.isEmpty())
        }
        NextCoreStateStore.open(root).use { reopened ->
            assertThrows(IllegalStateException::class.java) { reopened.stageLongTermAdmission(staged) }
            assertTrue(reopened.getSnapshot().admissions!!.isEmpty())
        }
    }

    @Test fun `failed confirmation keeps only the last committed pending record`() = withRoot { root ->
        val staging = File(root, "nextcore2/state.json.new")
        NextCoreStateStore.open(root).use { store ->
            val pending = store.stageLongTermAdmission(sampleAdmission())
            check(staging.mkdir())
            assertTrue(runCatching { store.confirmLongTermAdmission(pending) }.isFailure)
            assertThrows(IllegalStateException::class.java) { store.getSnapshot() }
        }
        check(staging.delete())
        NextCoreStateStore.open(root).use { assertFalse(it.getSnapshot().admissions!!.single().confirmed) }
    }

    @Test fun `abandoned half initialized and unbonded legacy uuid roots are quarantined safely`() = withRoot { root ->
        val debrisDir = File(root, "debris").apply { mkdirs() }
        val debrisNextCore = File(debrisDir, "nextcore2").apply { mkdirs() }
        File(debrisNextCore, "identity.bin.created").writeBytes("MDI1".encodeToByteArray())
        fun digest(alg: String, bytes: ByteArray) = java.security.MessageDigest.getInstance(alg).digest(bytes)
        fun idFor(p: File) = ProtectedLocalIdentity(p, ByteArray::copyOf, ByteArray::copyOf,
            { digest("SHA-256", it) }, { _, m -> digest("SHA-512", m) })
        NextCoreStateStore.openBound(debrisDir, idFor(debrisDir), { digest("SHA-256", it) }).use { store ->
            assertEquals(64, store.getSnapshot().localPeer.length)
        }
        assertEquals(1, debrisDir.listFiles { _, name -> name.startsWith("nextcore2.abandoned-") }!!.size)

        val legacyDir = File(root, "legacy").apply { mkdirs() }
        val legacyUuid = NextCoreStateStore.open(legacyDir).use { it.getSnapshot().localPeer }
        NextCoreStateStore.openBound(legacyDir, idFor(legacyDir), { digest("SHA-256", it) }).use { store ->
            assertNotEquals(legacyUuid, store.getSnapshot().localPeer)
            assertEquals(64, store.getSnapshot().localPeer.length)
        }
        assertEquals(1, legacyDir.listFiles { _, name -> name.startsWith("nextcore2.abandoned-") }!!.size)
    }

    private fun hex(value: Char, count: Int = 64) = value.toString().repeat(count)
    private fun sampleAdmission() = StoredAdmission(hex('1', 32), hex('2', 32), hex('3'), hex('4'), 1,
        hex('5'), hex('6'), hex('7'), hex('8', 32), 1, hex('f', 16), hex('9'), false)

    private fun withRoot(block: (File) -> Unit) {
        val root = Files.createTempDirectory("modi-nc2-state-").toFile()
        try { block(root) } finally { root.deleteRecursively() }
    }
}
