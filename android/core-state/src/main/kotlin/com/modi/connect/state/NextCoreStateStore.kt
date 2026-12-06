package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import java.io.*
import java.nio.channels.FileChannel
import java.nio.channels.FileLock
import java.nio.file.*
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Collections
import java.util.UUID

enum class RememberedPeerPolicy { Remembered, Revoked }
enum class RecoveryPhase { Allowed, Attempting, Exhausted, Stopped, Revoked, Succeeded, CleanupBlocked }
data class StoredPeer(val id: String, val alias: String?, val policy: RememberedPeerPolicy)
data class StoredRecovery(val scope: String, val peer: String, val provider: String, val cycle: UUID, val attempts: Int,
    val phase: RecoveryPhase, val notificationClaimed: Boolean)
data class NextCoreStateSnapshot(val schemaVersion: Int, val revision: Long, val localPeer: String, val peers: List<StoredPeer>,
    val recoveries: List<StoredRecovery>, val admissions: List<StoredAdmission>? = null, val trustDomain: StoredTrustDomain? = null,
    val pendingTrustImport: PendingTrustConfigurationImport? = null, val recoveryAuthority: StoredRecoveryAuthority? = null)
class RecoveryAttempt internal constructor(internal val owner: NextCoreStateStore, internal val record: StoredRecovery)

/** Host-only metadata, no automatic connection authority, credentials or serialized live activity.
 * Atomic move support is mandatory; failure never falls back to an in-place write. Not a security sandbox. */
class NextCoreStateStore private constructor(profileRoot: File, private val identity: BoundIdentity? = null) : AutoCloseable {
    private val gate = Any()
    private val path: File
    private val writer: FileChannel
    private val writerLock: FileLock
    private val liveAdmissions = mutableMapOf<String, AdmissionJournalEntry>()
    private var state: NextCoreStateSnapshot
    private var closed = false
    private var poisoned = false
    private val changeListeners = java.util.concurrent.CopyOnWriteArrayList<() -> Unit>()

    internal fun addChangeListener(listener: () -> Unit) {
        changeListeners.add(listener)
    }

    internal fun removeChangeListener(listener: () -> Unit) {
        changeListeners.remove(listener)
    }

    private fun notifyChanged() {
        changeListeners.forEach { it.invoke() }
    }
    companion object {
        fun open(profileRoot: File) = NextCoreStateStore(profileRoot)

        fun openBound(profileRoot: File, identity: ProtectedLocalIdentity, initialPeerId: (ByteArray) -> ByteArray,
            trustRoot: ProtectedLocalIdentity? = null,
            verifyTrustSignature: ((ByteArray, ByteArray, ByteArray) -> Boolean)? = null): NextCoreStateStore {
            require(identity.ownsProfile(profileRoot)) { "Identity belongs to another profile" }
            require(trustRoot == null || trustRoot.ownsProfile(profileRoot, trustDomainRoot = true)) {
                "Trust authority requires a separate key in the same profile"
            }
            return NextCoreStateStore(profileRoot, BoundIdentity(identity, initialPeerId, trustRoot, verifyTrustSignature))
        }
        internal fun checkNoLinks(path: File) {
            generateSequence(path.toPath().toAbsolutePath()) { it.parent }.forEach { check(!Files.isSymbolicLink(it)) { "Linked state paths are not admitted" } }
        }

        internal fun writeOwnedDocument(path: File, bytes: ByteArray) {
            val temporary = File(path.path + ".new")
            checkNoLinks(path); checkNoLinks(temporary)
            FileChannel.open(temporary.toPath(), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE).use { output ->
                val buffer = java.nio.ByteBuffer.wrap(bytes)
                while (buffer.hasRemaining()) output.write(buffer)
                output.force(true)
            }
            Files.move(temporary.toPath(), path.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
        }
    }
    init {
        require(profileRoot.isAbsolute) { "Absolute owned profile root required" }
        val fullProfile = profileRoot.toPath().normalize()
        val root = fullProfile.resolve("nextcore2").toFile(); checkNoLinks(root)
        if (shouldQuarantineAbandonedRoot(root, identity != null)) quarantineAbandonedRoot(fullProfile.toFile(), root)
        val existed = root.exists(); Files.createDirectories(root.toPath()); checkNoLinks(root)
        path = File(root, "state.json"); val lockPath = File(root, "state.json.lock"); checkNoLinks(lockPath)
        writer = FileChannel.open(lockPath.toPath(), StandardOpenOption.CREATE, StandardOpenOption.WRITE)
        try {
            writerLock = writer.tryLock() ?: throw IOException("Another owner holds the state store")
            checkNoLinks(path); val temporary = File(path.path + ".new"); checkNoLinks(temporary)
            state = when {
                path.isFile -> readOwnedDocument(path).also { if (temporary.isFile) Files.delete(temporary.toPath()) }
                temporary.isFile -> readOwnedDocument(temporary).also { Files.move(temporary.toPath(), path.toPath(), StandardCopyOption.ATOMIC_MOVE) }
                !existed -> NextCoreStateSnapshot(1, 1, identity?.readLocal(initialize = true) ?: UUID.randomUUID().toString(), emptyList(), emptyList()).also { write(it) }
                else -> throw IOException("Existing NextCore identity is missing; explicit recovery required")
            }
            if (state.recoveries.any { it.phase == RecoveryPhase.Attempting }) commit(state.copy(recoveries = state.recoveries.map {
                if (it.phase == RecoveryPhase.Attempting) it.copy(phase = if (it.attempts >= 5) RecoveryPhase.Exhausted else RecoveryPhase.Allowed) else it
            }))
        } catch (error: Throwable) { writer.close(); throw error }
    }

    private fun shouldQuarantineAbandonedRoot(root: File, openingBoundIdentity: Boolean): Boolean {
        if (!root.isDirectory) return false
        val stateFile = File(root, "state.json")
        val stagingFile = File(root, "state.json.new")
        val lockFile = File(root, "state.json.lock")
        val identityFile = File(root, "identity.bin")
        val identityStaging = File(root, "identity.bin.new")
        val identityMarker = File(root, "identity.bin.created")
        if (!stateFile.isFile && !stagingFile.isFile && !identityFile.isFile &&
            (identityMarker.isFile || identityStaging.isFile || !lockFile.isFile))
            return true
        if (openingBoundIdentity && !identityFile.isFile && !identityStaging.isFile && stateFile.isFile) {
            return runCatching {
                val snapshot = NextCoreStateCodec.read(stateFile)
                val parsed = UUID.fromString(snapshot.localPeer)
                snapshot.admissions == null && snapshot.trustDomain == null &&
                    parsed.toString().equals(snapshot.localPeer, ignoreCase = true)
            }.getOrDefault(false)
        }
        return false
    }

    private fun quarantineAbandonedRoot(profileDir: File, root: File) {
        val lockFile = File(root, "state.json.lock")
        checkNoLinks(lockFile)
        if (lockFile.isFile) {
            FileChannel.open(lockFile.toPath(), StandardOpenOption.READ, StandardOpenOption.WRITE).use { ch ->
                val acquired = ch.tryLock() ?: throw IOException("Another owner holds the state store")
                acquired.close()
            }
        }
        val stamp = java.time.format.DateTimeFormatter.ofPattern("yyyyMMdd'T'HHmmss'Z'")
            .withZone(java.time.ZoneOffset.UTC).format(java.time.Instant.now())
        val abandoned = File(profileDir, "nextcore2.abandoned-$stamp-${UUID.randomUUID().toString().take(8)}")
        checkNoLinks(abandoned)
        Files.move(root.toPath(), abandoned.toPath(), StandardCopyOption.ATOMIC_MOVE)
    }

    private fun readOwnedDocument(path: File): NextCoreStateSnapshot {
        val snapshot = NextCoreStateCodec.read(path)
        if (identity != null) {
            if (snapshot.localPeer != identity.readLocal(initialize = false) ||
                snapshot.admissions?.any { !identity.matches(it, snapshot.localPeer) } == true ||
                snapshot.trustDomain?.let { domain ->
                    !identity.matches(domain) || snapshot.recoveryAuthority?.let { recovery ->
                        !identity.verifySignature(domain.authorityKey(),
                            StoredRecoveryAuthority.message(domain, snapshot.localPeer, recovery.revision, recovery.publicKey),
                            StoredRecoveryAuthority.decode(recovery.rootSignature))
                    } == true
                } == true
            )
                throw IOException("Stored authority belongs to another identity")
        } else if (snapshot.localPeer.length == 64 && snapshot.localPeer.all { it in '0'..'9' || it in 'a'..'f' }) {
            throw IOException("Protected identity must be opened by its owner")
        }
        return snapshot
    }

    private class BoundIdentity(private val store: ProtectedLocalIdentity, private val initialPeerId: (ByteArray) -> ByteArray,
        private val trustRoot: ProtectedLocalIdentity?, private val verifyTrustSignature: ((ByteArray, ByteArray, ByteArray) -> Boolean)?) {
        fun readLocal(initialize: Boolean): String = derivePeer(if (initialize) store.initialize() else store.readPublicKey())

        fun matches(admission: StoredAdmission, localPeer: String): Boolean {
            if (admission.localPeer != localPeer || admission.identityAlgorithm != 1 || admission.publicKey.length != 64) return false
            val key = ByteArray(32) { index -> admission.publicKey.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
            return derivePeer(key) == admission.remotePeer
        }

        fun initializeTrustDomain(): StoredTrustDomain {
            val root = checkNotNull(trustRoot) { "No protected trust authority for this profile" }
            val publicKey = root.initialize()
            return StoredTrustDomain(hex(ByteArray(32).also(SecureRandom()::nextBytes)), derivePeer(publicKey), hex(publicKey), 1)
        }

        fun stageReplacementTrustDomain(previousDomainId: String): StoredTrustDomain {
            val root = checkNotNull(trustRoot) { "No protected trust authority for this profile" }
            val publicKey = root.stageReplacementDomainRoot()
            var domainId: String
            do {
                domainId = hex(ByteArray(32).also(SecureRandom()::nextBytes))
            } while (domainId == previousDomainId)
            return StoredTrustDomain(domainId, derivePeer(publicKey), hex(publicKey), 1)
        }

        fun commitReplacementTrustDomain() =
            checkNotNull(trustRoot) { "No protected trust authority for this profile" }.commitReplacementDomainRoot()

        fun discardReplacementTrustDomain() = trustRoot?.discardReplacementDomainRoot()

        fun matches(domain: StoredTrustDomain): Boolean {
            val publicKey = trustRoot?.readPublicKey() ?: return false
            return hex(publicKey) == domain.publicKey && derivePeer(publicKey) == domain.authorityPeer
        }

        fun verifySignature(key: ByteArray, message: ByteArray, signature: ByteArray): Boolean =
            signature.size == 64 && verifyTrustSignature?.invoke(key, message, signature.copyOf()) == true

        fun signTrustRecord(domain: StoredTrustDomain, message: ByteArray): ByteArray =
            checkNotNull(trustRoot) { "Protected domain authority is unavailable" }.sign(domain.authorityKey(), message)

        fun derivePeer(key: ByteArray): String {
            val peer = initialPeerId(key)
            if (peer.size != 32 || peer.all { it == 0.toByte() }) throw IOException("Invalid cryptographic peer identity")
            return hex(peer)
        }

        private fun hex(bytes: ByteArray) = bytes.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
    }

    /** Explicit local initialization for a fresh profile, after platform owner consent. */
    fun createFirstTrustDomain(): StoredTrustDomain = synchronized(gate) {
        ensureActive()
        check(identity != null && state.trustDomain == null && state.peers.isEmpty() && state.recoveries.isEmpty() &&
            state.admissions.isNullOrEmpty()) { "A first domain requires a fresh protected profile" }
        val domain = identity.initializeTrustDomain()
        commit(state.copy(schemaVersion = 3, admissions = emptyList(), trustDomain = domain))
        writeBackupReminderCore(StoredBackupReminder(domain.id, com.modi.connect.core.trust.TrustBackupReminderState.PendingFirstBackup, state.revision, null))
        notifyChanged()
        domain
    }
    fun getSnapshot(): NextCoreStateSnapshot = synchronized(gate) {
        ensureActive()
        state.copy(
            peers = Collections.unmodifiableList(state.peers.toList()),
            recoveries = Collections.unmodifiableList(state.recoveries.toList()),
            admissions = state.admissions?.let { Collections.unmodifiableList(it.toList()) },
            pendingTrustImport = state.pendingTrustImport?.let { it.copy(pendingPeers = Collections.unmodifiableList(it.pendingPeers.toList())) },
        )
    }

    fun getTrustBackupAvailability(): TrustBackupAvailability = synchronized(gate) {
        ensureActive()
        if (state.trustDomain == null) TrustBackupAvailability.Unavailable else TrustBackupAvailability.ConfigurationOnly
    }

    fun getTrustRecoverability(): com.modi.connect.core.trust.TrustRecoverabilitySnapshot = synchronized(gate) {
        ensureActive()
        val domain = state.trustDomain ?: return@synchronized com.modi.connect.core.trust.TrustRecoverabilitySnapshot(
            kind = com.modi.connect.core.trust.TrustRecoverabilityKind.Unavailable,
            hasTrustDomain = false,
            localIsDomainAdmin = false,
            canExportConfiguration = false,
            hasActiveRecoveryAuthority = false,
            activeRecoveryRevision = null,
            canRecoverExistingDomain = false,
            allCredentialsLostRequiresNewDomain = false,
        )
        val isAdmin = identity?.matches(domain) == true
        val hasRecovery = state.recoveryAuthority?.publicKey != null
        val recoveryRev = if (hasRecovery) state.recoveryAuthority!!.revision else null
        val kind = when {
            !isAdmin && !hasRecovery -> com.modi.connect.core.trust.TrustRecoverabilityKind.Unavailable
            hasRecovery -> com.modi.connect.core.trust.TrustRecoverabilityKind.ConfigurationAndIdentityRecovery
            else -> com.modi.connect.core.trust.TrustRecoverabilityKind.ConfigurationOnly
        }
        val canRecover = isAdmin || hasRecovery
        com.modi.connect.core.trust.TrustRecoverabilitySnapshot(
            kind = kind,
            hasTrustDomain = true,
            localIsDomainAdmin = isAdmin,
            canExportConfiguration = isAdmin,
            hasActiveRecoveryAuthority = hasRecovery,
            activeRecoveryRevision = recoveryRev,
            canRecoverExistingDomain = canRecover,
            allCredentialsLostRequiresNewDomain = !canRecover,
        )
    }

    fun localMatchesDomainRoot(): Boolean = synchronized(gate) {
        ensureActive()
        val domain = state.trustDomain ?: return@synchronized false
        identity?.matches(domain) == true
    }

    private data class StoredBackupReminder(
        val domainId: String,
        val state: com.modi.connect.core.trust.TrustBackupReminderState,
        val pendingSinceRevision: Long,
        val lastCompletedRevision: Long?,
    )

    private val backupReminderFile get() = File(path.parentFile, "trust-backup-reminder.json")

    fun getBackupReminderSnapshot(): com.modi.connect.core.trust.TrustBackupReminderSnapshot = synchronized(gate) {
        ensureActive()
        val domain = state.trustDomain
        if (domain == null || identity?.matches(domain) != true) {
            return@synchronized com.modi.connect.core.trust.TrustBackupReminderSnapshot(com.modi.connect.core.trust.TrustBackupReminderState.NotApplicable)
        }
        val stored = readBackupReminderCore(domain.id)
        if (stored == null) {
            com.modi.connect.core.trust.TrustBackupReminderSnapshot(
                com.modi.connect.core.trust.TrustBackupReminderState.PendingFirstBackup,
                domain.id,
                state.revision,
                null,
            )
        } else {
            com.modi.connect.core.trust.TrustBackupReminderSnapshot(
                stored.state,
                stored.domainId,
                stored.pendingSinceRevision,
                stored.lastCompletedRevision,
            )
        }
    }

    fun dismissBackupReminder(): com.modi.connect.core.trust.TrustBackupReminderSnapshot = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        check(identity?.matches(domain) == true) { "Protected domain authority is unavailable" }
        val existing = readBackupReminderCore(domain.id)
        val nextState = if (existing?.state == com.modi.connect.core.trust.TrustBackupReminderState.Completed) {
            com.modi.connect.core.trust.TrustBackupReminderState.Completed
        } else {
            com.modi.connect.core.trust.TrustBackupReminderState.Dismissed
        }
        val next = StoredBackupReminder(domain.id, nextState, existing?.pendingSinceRevision ?: state.revision, existing?.lastCompletedRevision)
        writeBackupReminderCore(next)
        notifyChanged()
        com.modi.connect.core.trust.TrustBackupReminderSnapshot(next.state, next.domainId, next.pendingSinceRevision, next.lastCompletedRevision)
    }

    fun markBackupCompleted(): com.modi.connect.core.trust.TrustBackupReminderSnapshot = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        check(identity?.matches(domain) == true) { "Protected domain authority is unavailable" }
        val existing = readBackupReminderCore(domain.id)
        val next = StoredBackupReminder(
            domain.id,
            com.modi.connect.core.trust.TrustBackupReminderState.Completed,
            existing?.pendingSinceRevision ?: state.revision,
            state.revision,
        )
        writeBackupReminderCore(next)
        notifyChanged()
        com.modi.connect.core.trust.TrustBackupReminderSnapshot(next.state, next.domainId, next.pendingSinceRevision, next.lastCompletedRevision)
    }

    private fun readBackupReminderCore(expectedDomainId: String): StoredBackupReminder? {
        val file = backupReminderFile
        checkNoLinks(file)
        if (!file.isFile) return null
        if (file.length() > 4096) throw IOException("Backup reminder metadata budget exceeded")
        val json = com.google.gson.JsonParser.parseString(file.readText(Charsets.UTF_8)).asJsonObject
        val domainId = json.get("domainId")?.asString ?: throw IOException("Invalid backup reminder metadata")
        if (domainId != expectedDomainId) return null
        val stateValue = com.modi.connect.core.trust.TrustBackupReminderState.valueOf(json.get("state").asString)
        val pendingSince = json.get("pendingSinceRevision").asLong
        val completed = json.get("lastCompletedRevision")?.takeIf { !it.isJsonNull }?.asLong
        return StoredBackupReminder(domainId, stateValue, pendingSince, completed)
    }

    private fun writeBackupReminderCore(reminder: StoredBackupReminder) {
        val obj = com.google.gson.JsonObject().apply {
            addProperty("domainId", reminder.domainId)
            addProperty("state", reminder.state.name)
            addProperty("pendingSinceRevision", reminder.pendingSinceRevision)
            if (reminder.lastCompletedRevision != null) addProperty("lastCompletedRevision", reminder.lastCompletedRevision)
        }
        writeOwnedDocument(backupReminderFile, com.google.gson.Gson().toJson(obj).toByteArray(Charsets.UTF_8))
    }

    /** Explicit local domain exit and new-domain creation when credentials are permanently lost.
     * Atomically stages both the replacement root and clean state before committing; old domain A rights are never inherited. */
    fun leaveOldDomainAndInitializeNewDomain(expectedOldDomainId: String): StoredTrustDomain = synchronized(gate) {
        require(StoredTrustDomain.isFingerprint(expectedOldDomainId)) { "Valid expected old domain identifier is required." }
        ensureActive()
        val oldDomain = checkNotNull(state.trustDomain) { "Current trust domain does not match the confirmed domain to leave." }
        check(oldDomain.id == expectedOldDomainId) { "Current trust domain does not match the confirmed domain to leave." }
        val localIdentity = checkNotNull(identity) { "Protected domain authority is unavailable." }
        val newDomain = localIdentity.stageReplacementTrustDomain(oldDomain.id)
        val nextState = NextCoreStateSnapshot(
            schemaVersion = 3,
            revision = Math.addExact(state.revision, 1),
            localPeer = state.localPeer,
            peers = emptyList(),
            recoveries = emptyList(),
            admissions = emptyList(),
            trustDomain = newDomain,
            pendingTrustImport = null,
            recoveryAuthority = null,
        )
        validate(nextState)
        val stateBytes = NextCoreStateCodec.encode(nextState)
        if (stateBytes.size > 262144) {
            localIdentity.discardReplacementTrustDomain()
            throw IOException("State budget exceeded")
        }
        val stagingState = File(path.path + ".new")
        try {
            checkNoLinks(path)
            checkNoLinks(stagingState)
            FileChannel.open(stagingState.toPath(), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE).use { output ->
                val buffer = java.nio.ByteBuffer.wrap(stateBytes)
                while (buffer.hasRemaining()) output.write(buffer)
                output.force(true)
            }
        } catch (error: Throwable) {
            localIdentity.discardReplacementTrustDomain()
            throw error
        }

        try {
            localIdentity.commitReplacementTrustDomain()
            Files.move(stagingState.toPath(), path.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
            state = nextState
            liveAdmissions.clear()
            writeBackupReminderCore(StoredBackupReminder(newDomain.id, com.modi.connect.core.trust.TrustBackupReminderState.PendingFirstBackup, state.revision, null))
            notifyChanged()
            newDomain
        } catch (error: Throwable) {
            poisoned = true
            throw error
        }
    }

    /** Called by the trusted QR responder after verifying the native request and current local consent. */
    fun tryConsumeQrInvitation(use: QrInvitationUse, nowUnixSeconds: Long): Boolean = synchronized(gate) {
        ensureActive()
        if (use.verifiedPeer == state.localPeer ||
            state.peers.any { it.id == use.verifiedPeer && it.policy == RememberedPeerPolicy.Revoked }
        ) return@synchronized false
        QrInvitationJournal.tryConsume(File(path.parentFile, "qr-consumption.bin"), use, nowUnixSeconds)
    }

    /** Trusted local enrollment owner only, after verifying the configured registration and obtaining consent. */
    fun beginPakeVerification(registration: String, nowUnixSeconds: Long, expiresUnixSeconds: Long, allowance: Int): String =
        synchronized(gate) {
            ensureActive()
            PakeVerificationBudget.begin(path.parentFile, registration, nowUnixSeconds, expiresUnixSeconds, allowance)
        }

    /** Reserves one attempt before making verifier material available to the exact native attempt. */
    fun tryReservePakeAttempt(registration: String, window: String, attempt: String, nowUnixSeconds: Long): Boolean =
        synchronized(gate) {
            ensureActive()
            PakeVerificationBudget.tryReserve(path.parentFile, registration, window, attempt, nowUnixSeconds)
        }

    /** Trusted provisioning only. The verifier comes from the approved PAKE registration provider. */
    fun storePakeVerifierRecord(registration: String, parametersDigest: String, record: ByteArray,
        protect: (ByteArray) -> ByteArray): Unit =
        synchronized(gate) {
            ensureActive()
            require(PakeVerificationBudget.isId(registration) && StoredTrustDomain.isFingerprint(parametersDigest)) {
                "Invalid PAKE registration scope"
            }
            ProtectedPakeVerifier.store(pakeVerifierPath(registration), registration, state.localPeer, parametersDigest, record, protect)
        }

    /** Exposes a borrowed verifier to the trusted native setup caller only after consuming its exact reservation. */
    fun withPakeVerifierRecord(registration: String, parametersDigest: String, window: String, attempt: String, nowUnixSeconds: Long,
        unprotect: (ByteArray) -> ByteArray, use: (ByteArray) -> Unit): Boolean = synchronized(gate) {
        ensureActive()
        if (!PakeVerificationBudget.isId(registration) || !StoredTrustDomain.isFingerprint(parametersDigest)) return@synchronized false
        val verifier = pakeVerifierPath(registration)
        checkNoLinks(verifier)
        if (!verifier.exists() || !tryReservePakeAttempt(registration, window, attempt, nowUnixSeconds)) return@synchronized false
        ProtectedPakeVerifier.read(verifier, registration, state.localPeer, parametersDigest, unprotect, use)
        true
    }

    private fun pakeVerifierPath(registration: String) = File(path.parentFile, "verifier-$registration.bin")

    /** Trusted host only, after authorizing the user's request. A distribution container must protect this snapshot. */
    fun captureTrustConfiguration(): TrustConfigurationSnapshot = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain to capture" }
        check(identity?.matches(domain) == true) { "Protected domain authority is unavailable" }
        val confirmed = state.admissions.orEmpty().filter { it.confirmed }
        val aliases = state.peers.associate { it.id to it.alias }
        val peers = confirmed.map { TrustConfigurationPeer(it.remotePeer, it.identityAlgorithm, it.publicKey, aliases[it.remotePeer]) }
            .distinct().sortedBy { it.peerId }
        val grants = confirmed.map { TrustConfigurationGrant(it.remotePeer, it.issuerPeer ?: domain.authorityPeer, it.grantRevision, it.permissionDigest) }
            .distinct().sortedWith(compareBy({ it.peerId }, { it.issuerPeer }, { it.revision }, { it.permissionDigest }))
        val revocations = state.peers.filter { it.policy == RememberedPeerPolicy.Revoked }.map { it.id }.sorted()
        TrustConfigurationSnapshot(1, state.localPeer, state.revision, domain, Collections.unmodifiableList(peers),
            Collections.unmodifiableList(grants), Collections.unmodifiableList(revocations))
    }

    fun sealTrustConfigurationBackup(backupKey: ByteArray): ByteArray = synchronized(gate) {
        val snapshot = captureTrustConfiguration()
        TrustConfigurationBackup.seal(snapshot, backupKey) { checkNotNull(identity).signTrustRecord(snapshot.domain, it) }
    }

    fun openTrustConfigurationBackup(file: ByteArray, backupKey: ByteArray): TrustConfigurationSnapshot = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain to verify" }
        TrustConfigurationBackup.open(file, backupKey, domain) { key, message, proof -> identity?.verifySignature(key, message, proof) == true }
    }

    /** Shows a possible configuration import without granting authority or modifying the profile. */
    fun previewTrustConfiguration(candidate: TrustConfigurationSnapshot): TrustImportPreview = synchronized(gate) {
        ensureActive()
        require(candidate.schemaVersion == 1 && candidate.sourceRevision > 0 && StoredTrustDomain.isFingerprint(candidate.sourcePeer) &&
            candidate.peers.size <= 128 && candidate.grants.size <= 128 && candidate.revokedPeers.size <= 256 &&
            candidate.peers.all { StoredTrustDomain.isFingerprint(it.peerId) }
        ) { "Invalid trust configuration scope" }
        if (state.trustDomain == null || state.trustDomain != candidate.domain)
            return@synchronized TrustImportPreview(TrustImportDisposition.ForeignDomain, emptyList(), emptyList())
        val presented = candidate.peers.map { it.peerId }.toSet()
        val revoked = state.peers.filter { it.policy == RememberedPeerPolicy.Revoked }.map { it.id }
        val blocked = presented.intersect(revoked).sorted()
        val olderThanLocal = candidate.sourcePeer == state.localPeer && candidate.sourceRevision < state.revision
        val pendingReview = state.pendingTrustImport
        val olderThanPending = pendingReview != null && candidate.sourcePeer == pendingReview.sourcePeer &&
            candidate.sourceRevision < pendingReview.sourceRevision
        if (olderThanLocal || olderThanPending)
            return@synchronized TrustImportPreview(TrustImportDisposition.StaleSource, emptyList(), Collections.unmodifiableList(blocked))
        val pending = (presented - blocked.toSet() - candidate.revokedPeers.toSet() - state.localPeer).sorted()
        TrustImportPreview(TrustImportDisposition.PendingVerification, Collections.unmodifiableList(pending),
            Collections.unmodifiableList(blocked))
    }

    /** Trusted host only. Stage the authenticated file for an explicit confirmation without retaining its key. */
    fun stageTrustConfigurationImport(file: ByteArray, backupKey: ByteArray): StagedTrustConfigurationImport = synchronized(gate) {
        ensureActive()
        if (file.size > TrustConfigurationBackup.maxFileBytes) throw IOException("Backup exceeds its file budget")
        val document = file.copyOf()
        val candidate = openTrustConfigurationBackup(document, backupKey)
        val preview = previewTrustConfiguration(candidate)
        check(preview.disposition == TrustImportDisposition.PendingVerification) {
            "Trust configuration cannot be staged in this profile"
        }
        val digest = MessageDigest.getInstance("SHA-256").digest(document).joinToString("") { "%02x".format(it) }
        val receipt = PendingTrustConfigurationImport(digest, candidate.sourcePeer, candidate.sourceRevision, preview.pendingPeers)
        StagedTrustConfigurationImport(this, state.revision, receipt, preview)
    }

    /** Commits review metadata only. Active trust remains under the enrollment and revocation owner. */
    fun commitTrustConfigurationImport(staged: StagedTrustConfigurationImport): PendingTrustConfigurationImport = synchronized(gate) {
        ensureActive()
        check(staged.owner === this && staged.revision == state.revision) {
            "Trust configuration preview no longer matches this owner and revision"
        }
        commit(state.copy(schemaVersion = maxOf(4, state.schemaVersion), pendingTrustImport = staged.receipt))
        staged.receipt
    }

    /** Trusted host only, after explicit local consent to enroll a distinct recovery credential. */
    fun getRecoveryKeyRegistrationMessage(publicKey: ByteArray): ByteArray = synchronized(gate) {
        prepareRecoveryRegistration(publicKey).message
    }

    fun registerRecoveryKey(publicKey: ByteArray, proof: ByteArray): StoredRecoveryAuthority = synchronized(gate) {
        val registration = prepareRecoveryRegistration(publicKey)
        check(registration.identity.verifySignature(StoredRecoveryAuthority.decode(registration.key), registration.message, proof)) {
            "Recovery credential possession was not verified"
        }
        commitRecoveryAuthority(registration.domain, registration.identity, registration.revision, registration.key)
    }

    fun revokeRecoveryKey(expectedRevision: Long): Unit = synchronized(gate) {
        val (domain, localIdentity) = recoveryOwner()
        val current = state.recoveryAuthority
        check(current?.publicKey != null && current.revision == expectedRevision) {
            "Recovery authority has changed or was already revoked"
        }
        commitRecoveryAuthority(domain, localIdentity, Math.addExact(current.revision, 1), null)
    }

    private data class RecoveryRegistration(val domain: StoredTrustDomain, val identity: BoundIdentity,
        val revision: Long, val key: String, val message: ByteArray)

    private fun prepareRecoveryRegistration(publicKey: ByteArray): RecoveryRegistration {
        val (domain, localIdentity) = recoveryOwner()
        require(publicKey.size == 32) { "A distinct recovery public key is required" }
        val key = publicKey.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
        require(StoredTrustDomain.isFingerprint(key) && key != domain.publicKey &&
            localIdentity.derivePeer(StoredRecoveryAuthority.decode(key)) != state.localPeer) {
            "A distinct recovery public key is required"
        }
        val revision = Math.addExact(state.recoveryAuthority?.revision ?: 0, 1)
        return RecoveryRegistration(domain, localIdentity, revision, key,
            StoredRecoveryAuthority.message(domain, state.localPeer, revision, key, state.revision))
    }

    private fun recoveryOwner(): Pair<StoredTrustDomain, BoundIdentity> {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "Protected recovery authority is unavailable" }
        check(identity?.matches(domain) == true) { "Protected recovery authority is unavailable" }
        return domain to identity
    }

    private fun commitRecoveryAuthority(domain: StoredTrustDomain, localIdentity: BoundIdentity, revision: Long,
        key: String?): StoredRecoveryAuthority {
        val signature = localIdentity.signTrustRecord(domain, StoredRecoveryAuthority.message(domain, state.localPeer, revision, key))
            .joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
        val recovery = StoredRecoveryAuthority(revision, key, signature)
        commit(state.copy(schemaVersion = 5, recoveryAuthority = recovery,
            admissions = checkNotNull(state.admissions).filter { it.recoveryRevision == null || it.confirmed }))
        liveAdmissions.entries.removeAll { it.value.admission.recoveryRevision != null && !it.value.confirmed }
        if (key != null) {
            val existing = readBackupReminderCore(domain.id)
            writeBackupReminderCore(StoredBackupReminder(domain.id, com.modi.connect.core.trust.TrustBackupReminderState.PendingFirstBackup, state.revision, existing?.lastCompletedRevision))
        }
        notifyChanged()
        return recovery
    }

    /** Trusted host only, for an exact prepared native admission after explicit recovery consent. */
    fun getRecoveryEnrollmentMessage(admission: StoredAdmission): ByteArray = synchronized(gate) {
        val (domain, _, recovery) = activeRecoveryAuthority(admission)
        StoredRecoveryAuthority.enrollmentMessage(domain, admission, recovery.revision)
    }

    fun stageRecoveredDomainAdmission(admission: StoredAdmission, proof: ByteArray): AdmissionJournalEntry = synchronized(gate) {
        val (domain, localIdentity, recovery) = activeRecoveryAuthority(admission)
        check(localIdentity.verifySignature(StoredRecoveryAuthority.decode(checkNotNull(recovery.publicKey)),
            StoredRecoveryAuthority.enrollmentMessage(domain, admission, recovery.revision), proof)) {
            "Current recovery proof was not accepted"
        }
        stageAdmission(admission.copy(recoveryRevision = recovery.revision))
    }

    /** Trusted host only, after separate consent to export the registered recovery credential. */
    fun sealRecoveryKeyBackup(backupKey: ByteArray, recoverySeed: ByteArray, derivePublicKey: (ByteArray) -> ByteArray): ByteArray =
        synchronized(gate) {
            val (domain, localIdentity) = recoveryOwner()
            val recovery = checkNotNull(state.recoveryAuthority?.takeIf { it.publicKey != null }) {
                "No current registered recovery credential"
            }
            TrustRecoveryBackup.seal(domain, recovery, backupKey, recoverySeed, derivePublicKey) {
                localIdentity.signTrustRecord(domain, it)
            }
        }

    /** Produces only the proof for an exact prepared admission under current recovery authority. */
    fun useRecoveryKeyBackupForAdmission(file: ByteArray, backupKey: ByteArray, admission: StoredAdmission,
        derivePublicKey: (ByteArray) -> ByteArray, signRecovery: (ByteArray, ByteArray) -> ByteArray): ByteArray = synchronized(gate) {
        val (domain, localIdentity, recovery) = activeRecoveryAuthority(admission)
        TrustRecoveryBackup.signAdmission(domain, recovery, file, backupKey,
            StoredRecoveryAuthority.enrollmentMessage(domain, admission, recovery.revision),
            localIdentity::verifySignature, derivePublicKey, signRecovery)
    }

    private fun activeRecoveryAuthority(admission: StoredAdmission): Triple<StoredTrustDomain, BoundIdentity, StoredRecoveryAuthority> {
        val (domain, localIdentity) = recoveryOwner()
        validatePreparedAdmission(admission)
        val recovery = state.recoveryAuthority
        check(recovery?.publicKey != null && recovery.publicKey != admission.publicKey) {
            "Recovery requires an active credential separate from the new identity"
        }
        return Triple(domain, localIdentity, recovery)
    }


    /** Trusted local policy calls this after consent and an exact prepared admission. */
    fun stageLongTermAdmission(admission: StoredAdmission): AdmissionJournalEntry = synchronized(gate) {
        ensureActive()
        check(state.trustDomain == null) { "This device requires its current domain's enrollment authority" }
        validatePreparedAdmission(admission)
        stageAdmission(admission)
    }

    /** Produces the exact bytes for the current domain's authorized local signer. */
    fun getDomainEnrollmentMessage(admission: StoredAdmission): ByteArray = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        validatePreparedAdmission(admission)
        domain.enrollmentMessage(admission)
    }

    fun stageDomainAdmission(admission: StoredAdmission, signature: ByteArray): AdmissionJournalEntry = synchronized(gate) {
        ensureActive()
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        validatePreparedAdmission(admission)
        check(identity?.verifySignature(domain.authorityKey(), domain.enrollmentMessage(admission), signature) == true) {
            "Current domain enrollment proof was not accepted"
        }
        stageAdmission(admission)
    }

    fun getDomainDelegationMessage(admission: StoredAdmission, issuerPublicKey: ByteArray): ByteArray = synchronized(gate) {
        ensureActive()
        validatePreparedAdmission(admission)
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        require(issuerPublicKey.size == 32) { "Invalid domain issuer key" }
        val key = issuerPublicKey.copyOf()
        requireDomainIssuer(admission, key)
        domain.delegationMessage(admission, key)
    }

    fun stageDelegatedDomainAdmission(admission: StoredAdmission, issuerPublicKey: ByteArray,
        rootProof: ByteArray, issuerProof: ByteArray): AdmissionJournalEntry = synchronized(gate) {
        ensureActive()
        validatePreparedAdmission(admission)
        val domain = checkNotNull(state.trustDomain) { "No active trust domain" }
        require(issuerPublicKey.size == 32) { "Invalid domain issuer key" }
        val key = issuerPublicKey.copyOf()
        val issuer = requireDomainIssuer(admission, key)
        check(identity != null && identity.verifySignature(domain.authorityKey(), domain.delegationMessage(admission, key), rootProof) &&
            identity.verifySignature(key, domain.enrollmentMessage(admission), issuerProof)
        ) { "Scoped domain delegation proof was not accepted" }
        stageAdmission(admission.copy(issuerPeer = issuer.admission.remotePeer), issuer)
    }

    private fun requireDomainIssuer(admission: StoredAdmission, issuerKey: ByteArray): AdmissionJournalEntry {
        require(identity != null && issuerKey.any { it != 0.toByte() }) { "Invalid domain issuer key" }
        val peer = identity.derivePeer(issuerKey)
        val publicKey = issuerKey.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
        check(peer != admission.remotePeer && peer != state.trustDomain?.authorityPeer) { "Delegation requires a separate directly authorized issuer" }
        return checkNotNull(liveAdmissions.values.firstOrNull { entry ->
            entry.confirmed && entry.issuer == null && entry.admission.recoveryRevision == null &&
                entry.admission.remotePeer == peer && entry.admission.publicKey == publicKey
        }) { "Domain issuer has no current directly authorized admission" }
    }

    private fun validatePreparedAdmission(admission: StoredAdmission) {
        require(!admission.confirmed && admission.issuerPeer == null && admission.recoveryRevision == null &&
            admission.isValid() && identity?.matches(admission, state.localPeer) != false) {
            "Invalid prepared admission"
        }
        check(state.peers.none { it.id == admission.remotePeer && it.policy == RememberedPeerPolicy.Revoked }) {
            "Peer authorization was withdrawn"
        }
    }

    private fun stageAdmission(admission: StoredAdmission, issuer: AdmissionJournalEntry? = null): AdmissionJournalEntry {
        val existing = state.admissions.orEmpty()
        liveAdmissions[admission.instance]?.takeIf { it.admission == admission && it.issuer === issuer }?.let { return it }
        check(existing.none { it.instance == admission.instance || it.authorization == admission.authorization }) {
            "Admission association was already used"
        }
        check(existing.none {
            it.localPeer == admission.localPeer && it.remotePeer == admission.remotePeer &&
                (it.identityAlgorithm != admission.identityAlgorithm || it.publicKey != admission.publicKey)
        }) { "Identity rotation requires separate authority" }
        commit(state.copy(schemaVersion = maxOf(2, state.schemaVersion), admissions = existing + admission))
        return AdmissionJournalEntry(this, admission, issuer).also { liveAdmissions[admission.instance] = it }
    }

    /** Called after the exact native owner reports joint committed Ready. */
    fun confirmLongTermAdmission(entry: AdmissionJournalEntry): Unit = synchronized(gate) {
        ensureActive()
        val admission = entry.admission
        check(entry.owner === this && liveAdmissions[admission.instance] === entry && entry.issuer?.let(::isLive) != false) {
            "Admission confirmation has no live authority"
        }
        val records = checkNotNull(state.admissions)
        val current = records.singleOrNull { it.instance == admission.instance }
        check(current?.copy(confirmed = false) == admission) { "Admission confirmation does not match the stored grant" }
        if (!checkNotNull(current).confirmed)
            commit(state.copy(admissions = records.map { if (it == current) it.copy(confirmed = true) else it }))
        entry.confirmed = true
    }
    /** Checks the exact live commit. A reopened journal preserves evidence only. */
    fun isCurrentConfirmedAdmission(entry: AdmissionJournalEntry): Boolean = synchronized(gate) {
        !closed && !poisoned && isLive(entry) && entry.issuer?.let(::isLive) != false
    }

    private fun isLive(entry: AdmissionJournalEntry): Boolean = entry.owner === this && entry.confirmed &&
        liveAdmissions[entry.admission.instance] === entry

    fun remember(peer: PeerId, alias: String?): Unit = synchronized(gate) {
        ensureActive(); validatePeer(peer.value); require(peer.value != state.localPeer)
        // Updating the directory must not undo a prior authorization withdrawal.
        if (state.peers.any { it.id == peer.value && it.policy == RememberedPeerPolicy.Revoked }) return@synchronized
        commit(state.copy(peers = state.peers.filter { it.id != peer.value } + StoredPeer(peer.value, alias, RememberedPeerPolicy.Remembered)))
    }
    fun revoke(peer: PeerId): Unit = synchronized(gate) {
        ensureActive(); validatePeer(peer.value); require(peer.value != state.localPeer)
        commit(state.copy(peers = state.peers.filter { it.id != peer.value } + StoredPeer(peer.value, state.peers.singleOrNull { it.id == peer.value }?.alias, RememberedPeerPolicy.Revoked),
            recoveries = state.recoveries.map { if (it.peer == peer.value && it.phase != RecoveryPhase.CleanupBlocked) it.copy(phase = RecoveryPhase.Revoked) else it },
            admissions = state.admissions?.filter { it.remotePeer != peer.value && it.issuerPeer != peer.value },
            pendingTrustImport = state.pendingTrustImport?.let { it.copy(pendingPeers = it.pendingPeers - peer.value) }))
        liveAdmissions.entries.removeAll { it.value.admission.remotePeer == peer.value || it.value.admission.issuerPeer == peer.value }
    }
    /** Only an independently authorized manual connection may reset a cycle; never a discovery callback. */
    fun beginManualRecovery(scope: String, peer: PeerId, provider: TransportProviderId): UUID = synchronized(gate) {
        ensureActive()
        check(state.trustDomain == null) { "Recovery requires verified domain authorization" }
        check(state.peers.any { it.id == peer.value && it.policy == RememberedPeerPolicy.Remembered }) { "No remembered peer policy" }
        check(state.recoveries.none { it.scope == scope && it.phase == RecoveryPhase.CleanupBlocked }) { "Manual retry cannot bypass incomplete cleanup" }
        val record = StoredRecovery(scope, peer.value, provider.value, UUID.randomUUID(), 0, RecoveryPhase.Allowed, false)
        commit(state.copy(recoveries = state.recoveries.filter { it.scope != scope } + record)); record.cycle
    }
    fun tryReserveAttempt(scope: String, expectedCycle: UUID? = null): RecoveryAttempt? = synchronized(gate) {
        ensureActive()
        if (state.trustDomain != null) return@synchronized null
        val current = find(scope)
        if (expectedCycle != null && current.cycle != expectedCycle) return@synchronized null
        if (current.phase != RecoveryPhase.Allowed || current.attempts >= 5 ||
            state.peers.none { it.id == current.peer && it.policy == RememberedPeerPolicy.Remembered }
        ) return@synchronized null
        val next = current.copy(attempts = current.attempts + 1, phase = RecoveryPhase.Attempting)
        replace(next); RecoveryAttempt(this, next)
    }
    fun completeAttempt(attempt: RecoveryAttempt, succeeded: Boolean): Unit = synchronized(gate) {
        ensureActive(); val current = find(attempt.record.scope)
        check(attempt.owner === this && current.cycle == attempt.record.cycle && current.attempts == attempt.record.attempts && current.phase == RecoveryPhase.Attempting) { "Late or foreign recovery result" }
        replace(current.copy(phase = if (succeeded) RecoveryPhase.Succeeded else if (current.attempts >= 5) RecoveryPhase.Exhausted else RecoveryPhase.Allowed))
    }
    /** An observer/restarted process has no live successful-result token and cannot refresh this budget. */
    fun renewAuthenticatedCycle(proof: RecoveryAttempt): Unit = synchronized(gate) {
        ensureActive(); val current = find(proof.record.scope)
        check(proof.owner === this && current.cycle == proof.record.cycle && current.attempts == proof.record.attempts && current.phase == RecoveryPhase.Succeeded &&
            state.peers.any { it.id == current.peer && it.policy == RememberedPeerPolicy.Remembered }) { "Current authenticated recovery proof required" }
        replace(current.copy(cycle = UUID.randomUUID(), attempts = 0, phase = RecoveryPhase.Allowed, notificationClaimed = false))
    }
    fun stopRecovery(scope: String, expectedCycle: UUID): Boolean = synchronized(gate) {
        ensureActive(); val current = find(scope); if (current.cycle != expectedCycle) return@synchronized false
        replace(current.copy(phase = if (current.phase == RecoveryPhase.CleanupBlocked) RecoveryPhase.CleanupBlocked else RecoveryPhase.Stopped)); true
    }
    fun blockRecoveryForCleanup(scope: String, expectedCycle: UUID): Boolean = synchronized(gate) {
        ensureActive(); val current = find(scope); if (current.cycle != expectedCycle) return@synchronized false
        replace(current.copy(phase = RecoveryPhase.CleanupBlocked)); true
    }
    fun stopRecovery(scope: String): Unit = synchronized(gate) {
        ensureActive(); val current = find(scope); replace(current.copy(phase = if (current.phase == RecoveryPhase.CleanupBlocked) RecoveryPhase.CleanupBlocked else RecoveryPhase.Stopped))
    }
    fun blockRecoveryForCleanup(scope: String): Unit = synchronized(gate) { ensureActive(); replace(find(scope).copy(phase = RecoveryPhase.CleanupBlocked)) }
    fun tryClaimExhaustedNotification(scope: String, expectedCycle: UUID? = null): Boolean = synchronized(gate) {
        ensureActive(); val current = find(scope)
        if (expectedCycle != null && current.cycle != expectedCycle || current.phase != RecoveryPhase.Exhausted || current.notificationClaimed) return@synchronized false
        replace(current.copy(notificationClaimed = true)); true
    }
    private fun find(scope: String) = state.recoveries.singleOrNull { it.scope == scope } ?: error("Unknown recovery scope")
    private fun replace(record: StoredRecovery) = commit(state.copy(recoveries = state.recoveries.map { if (it.scope == record.scope) record else it }))
    private fun commit(candidate: NextCoreStateSnapshot) {
        val next = candidate.copy(revision = Math.addExact(state.revision, 1)); validate(next)
        try { write(next); state = next } catch (error: Exception) { poisoned = true; throw error }
        notifyChanged()
    }
    private fun write(snapshot: NextCoreStateSnapshot) {
        validate(snapshot); val bytes = NextCoreStateCodec.encode(snapshot); check(bytes.size <= 262144)
        writeOwnedDocument(path, bytes)
    }
    private fun ensureActive() { check(!closed) { "State owner closed" }; check(!poisoned) { "State write outcome requires reopening and validation" } }
    override fun close(): Unit = synchronized(gate) { if (!closed) { closed = true; try { writerLock.release() } finally { writer.close() } } }
}

internal fun validatePeer(value: String) { require(PeerId.tryParse(value) != null && value.none(Char::isISOControl)) { "Invalid peer identity" } }
internal fun validate(state: NextCoreStateSnapshot) {
    require(state.schemaVersion in 1..5 && (state.schemaVersion >= 2) == (state.admissions != null) &&
        (state.schemaVersion >= 3) == (state.trustDomain != null) && state.trustDomain?.isValid(state.localPeer) != false &&
        (state.schemaVersion >= 4 || state.pendingTrustImport == null) && (state.schemaVersion != 4 || state.pendingTrustImport != null) &&
        (state.schemaVersion == 5) == (state.recoveryAuthority != null) && state.recoveryAuthority?.isValid() != false &&
        state.revision > 0 && state.peers.size <= 256 && state.recoveries.size <= 256) { "Unknown schema or invalid budget" }
    validatePeer(state.localPeer)
    require(state.peers.map { it.id }.distinct().size == state.peers.size && state.recoveries.map { it.scope }.distinct().size == state.recoveries.size)
    state.peers.forEach { peer -> validatePeer(peer.id); require(peer.id != state.localPeer && (peer.alias == null || peer.alias.length <= 128 && peer.alias.none(Char::isISOControl))) }
    state.pendingTrustImport?.let { pending ->
        require(StoredTrustDomain.isFingerprint(pending.backupDigest) && StoredTrustDomain.isFingerprint(pending.sourcePeer) &&
            pending.sourceRevision > 0 && pending.pendingPeers.size <= 128 &&
            pending.pendingPeers.distinct().size == pending.pendingPeers.size && pending.pendingPeers.all { peer ->
                StoredTrustDomain.isFingerprint(peer) && peer != state.localPeer &&
                    state.peers.none { it.id == peer && it.policy == RememberedPeerPolicy.Revoked }
            }) { "Invalid pending trust configuration" }
    }
    state.recoveries.forEach { record ->
        require(CapabilityId.tryParse(record.scope) != null && TransportProviderId.tryParse(record.provider) != null && record.cycle != UUID(0, 0) && record.attempts in 0..5)
        require(state.peers.any { it.id == record.peer } && (record.phase != RecoveryPhase.Exhausted || record.attempts == 5) && (record.phase != RecoveryPhase.Attempting || record.attempts > 0))
        if (record.phase in listOf(RecoveryPhase.Allowed, RecoveryPhase.Attempting)) require(state.peers.single { it.id == record.peer }.policy == RememberedPeerPolicy.Remembered)
    }
    state.admissions?.let { admissions ->
        require(admissions.size <= 128 && admissions.all { item ->
            item.isValid() && state.peers.none { it.id == item.remotePeer && it.policy == RememberedPeerPolicy.Revoked } &&
                (item.issuerPeer == null || state.trustDomain != null && admissions.any { parent ->
                    parent.confirmed && parent.issuerPeer == null && parent.recoveryRevision == null && parent.remotePeer == item.issuerPeer
                }) && (item.recoveryRevision == null || state.recoveryAuthority?.let { authority ->
                    item.recoveryRevision <= authority.revision &&
                        (item.confirmed || authority.publicKey != null && item.recoveryRevision == authority.revision)
                } == true)
        })
        require(admissions.map { it.instance }.toSet().size == admissions.size)
        require(admissions.map { it.authorization }.toSet().size == admissions.size)
        require(admissions.groupBy { it.localPeer to it.remotePeer }.values.all { group ->
            group.map { it.identityAlgorithm to it.publicKey }.distinct().size == 1
        })
    }
}
