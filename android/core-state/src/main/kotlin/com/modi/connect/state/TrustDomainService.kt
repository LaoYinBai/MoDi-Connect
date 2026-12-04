package com.modi.connect.state

import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.IChannelFactory
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.peers.PeerDirectorySnapshot
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.core.protocols.ProtocolSessionSnapshot
import com.modi.connect.core.sessions.SessionDirectorySnapshot
import com.modi.connect.core.trust.*
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.flow.firstOrNull
import kotlinx.coroutines.withContext
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.Instant
import java.util.Arrays
import java.util.Collections
import java.util.UUID

/** Protected CoreService implementation backing ITrustDomainDirectory, ITrustUpdates and ITrustRecoveryCommands.
 * Keeps Active session facts, Observed discovery facts and Trusted domain/grant facts strictly separated. */
class TrustDomainService private constructor(
    private val store: NextCoreStateStore?,
    private val diagnosticCode: String?,
    private val protocolSessions: () -> List<ProtocolSessionSnapshot>,
    private val sessionTopology: () -> SessionDirectorySnapshot,
    private val peerDirectory: () -> PeerDirectorySnapshot,
    private val derivePublicKey: ((ByteArray) -> ByteArray)?,
    private val signWithSeed: ((ByteArray, ByteArray) -> ByteArray)?,
) : ITrustDomainDirectory, ITrustRecoveryCommands, AutoCloseable {

    constructor(
        store: NextCoreStateStore,
        protocolSessions: () -> List<ProtocolSessionSnapshot> = { emptyList() },
        sessionTopology: () -> SessionDirectorySnapshot = { SessionDirectorySnapshot(emptyList()) },
        peerDirectory: () -> PeerDirectorySnapshot = { PeerDirectorySnapshot(0, emptyList(), emptyList(), emptyList()) },
        derivePublicKey: ((ByteArray) -> ByteArray)? = null,
        signWithSeed: ((ByteArray, ByteArray) -> ByteArray)? = null,
    ) : this(store, null, protocolSessions, sessionTopology, peerDirectory, derivePublicKey, signWithSeed)

    private val gate = Any()
    private val updates = TrustUpdateHub(::buildSnapshot)
    private val storeListener: () -> Unit = { notifyExternalStateChanged() }
    private val stagedImports = mutableMapOf<UUID, Pair<StagedTrustConfigurationImport, TrustImportDiffSnapshot>>()
    private val leaveConfirmations = mutableMapOf<UUID, LeaveDomainConfirmationReceipt>()
    private val transferConsents = mutableMapOf<UUID, TrustTransferConsentReceipt>()
    private var closed = false

    init {
        store?.addChangeListener(storeListener)
    }

    companion object {
        val transferCapability: CapabilityId = CapabilityId.parse("trust.backup-transfer")
        val transferChannel: ChannelId = ChannelId.parse("trust/backup-transfer")

        /** Safe read-only diagnostic mode when local identity or state is corrupted on disk. */
        fun forCorruptedProfile(
            diagnosticCode: String,
            protocolSessions: () -> List<ProtocolSessionSnapshot> = { emptyList() },
            sessionTopology: () -> SessionDirectorySnapshot = { SessionDirectorySnapshot(emptyList()) },
            peerDirectory: () -> PeerDirectorySnapshot = { PeerDirectorySnapshot(0, emptyList(), emptyList(), emptyList()) },
        ): TrustDomainService {
            require(diagnosticCode.isNotBlank()) { "A non-empty diagnostic code is required." }
            return TrustDomainService(null, diagnosticCode, protocolSessions, sessionTopology, peerDirectory, null, null)
        }

        /** Attempts to open a bound store; if existing identity or state is corrupted, preserves all files untouched
         * on disk and returns a diagnostic-mode TrustDomainService. */
        fun openBoundOrDiagnostic(
            profileRoot: File,
            identity: ProtectedLocalIdentity,
            initialPeerId: (ByteArray) -> ByteArray,
            trustRoot: ProtectedLocalIdentity? = null,
            verifyTrustSignature: ((ByteArray, ByteArray, ByteArray) -> Boolean)? = null,
            derivePublicKey: ((ByteArray) -> ByteArray)? = null,
            signWithSeed: ((ByteArray, ByteArray) -> ByteArray)? = null,
            protocolSessions: () -> List<ProtocolSessionSnapshot> = { emptyList() },
            sessionTopology: () -> SessionDirectorySnapshot = { SessionDirectorySnapshot(emptyList()) },
            peerDirectory: () -> PeerDirectorySnapshot = { PeerDirectorySnapshot(0, emptyList(), emptyList(), emptyList()) },
        ): Pair<TrustDomainService, NextCoreStateStore?> = try {
            val opened = NextCoreStateStore.openBound(profileRoot, identity, initialPeerId, trustRoot, verifyTrustSignature)
            TrustDomainService(opened, protocolSessions, sessionTopology, peerDirectory, derivePublicKey, signWithSeed) to opened
        } catch (error: Throwable) {
            when (error) {
                is IOException, is GeneralSecurityException, is IllegalArgumentException, is IllegalStateException -> {
                    val code = if (error is GeneralSecurityException) "IDENTITY_CRYPTO_CORRUPT" else "IDENTITY_OR_STATE_CORRUPT"
                    forCorruptedProfile(code, protocolSessions, sessionTopology, peerDirectory) to null
                }
                else -> throw error
            }
        }
    }

    fun notifyExternalStateChanged() = updates.publish()

    fun createDirectoryView(): ITrustDomainDirectory = ReadOnlyDirectoryView(this)

    fun createBorrowedRecoveryCommands(): ITrustRecoveryCommands = BorrowedRecoveryCommands(this)

    internal fun createUpdatesView(resources: IResourceScope): ITrustUpdates = updates.createScopedView(resources)

    override fun getSnapshot(): TrustDomainViewSnapshot = buildSnapshot()

    override fun getRecoverability(): TrustRecoverabilitySnapshot {
        val healthy = tryGetHealthyStore()
        return healthy?.getTrustRecoverability() ?: TrustRecoverabilitySnapshot(
            kind = TrustRecoverabilityKind.Unavailable,
            hasTrustDomain = false,
            localIsDomainAdmin = false,
            canExportConfiguration = false,
            hasActiveRecoveryAuthority = false,
            activeRecoveryRevision = null,
            canRecoverExistingDomain = false,
            allCredentialsLostRequiresNewDomain = false,
        )
    }

    override fun subscribe(observer: ITrustSnapshotObserver): AutoCloseable = updates.subscribeDirect(observer)

    override fun initializeFirstTrustDomain(): TrustedDomainAnchorSnapshot {
        val healthy = requireHealthyStore()
        val domain = healthy.createFirstTrustDomain()
        return toAnchor(domain, healthy.localMatchesDomainRoot())
    }

    override fun dismissBackupReminder(): TrustBackupReminderSnapshot = requireHealthyStore().dismissBackupReminder()

    override fun captureConfigurationSnapshot(): TrustConfigurationDocumentSnapshot {
        val healthy = requireHealthyStore()
        return toDocumentSnapshot(healthy.captureTrustConfiguration(), healthy.localMatchesDomainRoot())
    }

    override fun exportConfigurationBackup(passphrase: TrustSecretPassphrase, kdfIterations: Int): ByteArray {
        val healthy = requireHealthyStore()
        val envelope = TrustPassphraseBackup.wrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            passphrase,
            kdfIterations,
        ) { derivedKey -> healthy.sealTrustConfigurationBackup(derivedKey) }
        healthy.markBackupCompleted()
        return envelope
    }

    override fun verifyConfigurationBackup(
        encryptedEnvelope: ByteArray,
        passphrase: TrustSecretPassphrase,
    ): TrustConfigurationDocumentSnapshot {
        val healthy = requireHealthyStore()
        val opened = TrustPassphraseBackup.unwrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            encryptedEnvelope,
            passphrase,
        ) { inner, derivedKey -> healthy.openTrustConfigurationBackup(inner, derivedKey) }
        return toDocumentSnapshot(opened, healthy.localMatchesDomainRoot())
    }

    override fun stageConfigurationBackupImport(
        encryptedEnvelope: ByteArray,
        passphrase: TrustSecretPassphrase,
    ): StagedTrustBackupReceipt {
        val healthy = requireHealthyStore()
        return TrustPassphraseBackup.unwrapWithPassphrase(
            TrustTransferPayloadKind.ConfigurationBackup,
            encryptedEnvelope,
            passphrase,
        ) { inner, derivedKey ->
            val candidate = healthy.openTrustConfigurationBackup(inner, derivedKey)
            val current = healthy.getSnapshot()
            val preview = healthy.previewTrustConfiguration(candidate)
            val digest = sha256Hex(inner)
            val diff = buildImportDiff(current, candidate, preview, digest)
            check(preview.disposition == TrustImportDisposition.PendingVerification) {
                "Trust configuration import rejected with disposition ${diff.disposition}."
            }
            val staged = healthy.stageTrustConfigurationImport(inner, derivedKey)
            val stageId = UUID.randomUUID()
            val receipt = StagedTrustBackupReceipt(stageId, staged.revision, diff)
            synchronized(gate) {
                if (stagedImports.size >= 32) stagedImports.clear()
                stagedImports[stageId] = staged to diff
            }
            receipt
        }
    }

    override fun commitConfigurationBackupImport(staged: StagedTrustBackupReceipt): TrustPendingReviewSnapshot {
        val healthy = requireHealthyStore()
        val handle = synchronized(gate) {
            stagedImports.remove(staged.stageId)?.first
                ?: throw IllegalStateException("Unknown or already consumed staged trust configuration import.")
        }
        val committed = healthy.commitTrustConfigurationImport(handle)
        return toPendingReview(committed)
    }

    override fun registerOrRotateRecoveryBundle(
        passphrase: TrustSecretPassphrase,
        kdfIterations: Int,
    ): ExportedIdentityRecoveryBundle {
        val healthy = requireHealthyStore()
        val derive = checkNotNull(derivePublicKey) { "Recovery key derivation provider is unavailable." }
        val sign = checkNotNull(signWithSeed) { "Recovery key signing provider is unavailable." }

        val recoverySeed = ByteArray(32).also { SecureRandom().nextBytes(it) }
        return try {
            val recoveryPublicKey = derive(recoverySeed)
            if (recoveryPublicKey.size != 32) throw IOException("Invalid derived recovery public key size.")
            val registrationMessage = healthy.getRecoveryKeyRegistrationMessage(recoveryPublicKey)
            val possessionProof = sign(recoverySeed, registrationMessage)
            val authority = healthy.registerRecoveryKey(recoveryPublicKey, possessionProof)
            val domain = checkNotNull(healthy.getSnapshot().trustDomain)
            val envelope = TrustPassphraseBackup.wrapWithPassphrase(
                TrustTransferPayloadKind.IdentityRecoveryBundle,
                passphrase,
                kdfIterations,
            ) { derivedKey -> healthy.sealRecoveryKeyBackup(derivedKey, recoverySeed, derive) }
            healthy.markBackupCompleted()
            val descriptor = IdentityRecoveryBundleDescriptor(
                domainId = domain.id,
                rootRevision = domain.rootRevision,
                recoveryRevision = authority.revision,
                recoveryPublicKeyHex = checkNotNull(authority.publicKey),
                envelopeSha256 = sha256Hex(envelope),
            )
            ExportedIdentityRecoveryBundle(descriptor, envelope)
        } finally {
            Arrays.fill(recoverySeed, 0.toByte())
        }
    }

    override fun revokeRecoveryCredentials(expectedRecoveryRevision: Long) {
        requireHealthyStore().revokeRecoveryKey(expectedRecoveryRevision)
    }

    override fun authorizeNewBoundKeyWithRecoveryBundle(
        encryptedRecoveryBundle: ByteArray,
        passphrase: TrustSecretPassphrase,
        newBoundDeviceClaim: TrustPreparedRecoveryClaim,
    ): TrustedPeerGrantSnapshot {
        val healthy = requireHealthyStore()
        val derive = checkNotNull(derivePublicKey) { "Recovery key derivation provider is unavailable." }
        val sign = checkNotNull(signWithSeed) { "Recovery key signing provider is unavailable." }

        val current = healthy.getSnapshot()
        val domain = checkNotNull(current.trustDomain) { "No active trust domain." }
        if (newBoundDeviceClaim.newBoundPublicKeyHex.equals(domain.publicKey, ignoreCase = true) ||
            current.recoveryAuthority?.publicKey?.equals(newBoundDeviceClaim.newBoundPublicKeyHex, ignoreCase = true) == true
        ) {
            throw IllegalStateException("New bound device key must be distinct from domain and recovery keys; private keys are never cloned.")
        }

        val prepared = StoredAdmission(
            instance = newBoundDeviceClaim.instanceHex,
            logicalSession = newBoundDeviceClaim.logicalSessionHex,
            localPeer = newBoundDeviceClaim.localPeer.value,
            remotePeer = newBoundDeviceClaim.remotePeer.value,
            identityAlgorithm = newBoundDeviceClaim.identityAlgorithm,
            publicKey = newBoundDeviceClaim.newBoundPublicKeyHex,
            bindingDigest = newBoundDeviceClaim.bindingDigestHex,
            mechanismDigest = newBoundDeviceClaim.mechanismDigestHex,
            authorization = newBoundDeviceClaim.authorizationHex,
            grantRevision = newBoundDeviceClaim.grantRevision,
            grantDeadline = newBoundDeviceClaim.grantDeadlineHex,
            permissionDigest = newBoundDeviceClaim.permissionDigestHex,
            confirmed = false,
        )

        val proof = TrustPassphraseBackup.unwrapWithPassphrase(
            TrustTransferPayloadKind.IdentityRecoveryBundle,
            encryptedRecoveryBundle,
            passphrase,
        ) { inner, derivedKey -> healthy.useRecoveryKeyBackupForAdmission(inner, derivedKey, prepared, derive, sign) }

        val journal = healthy.stageRecoveredDomainAdmission(prepared, proof)
        healthy.confirmLongTermAdmission(journal)
        val updated = healthy.getSnapshot()
        val confirmed = checkNotNull(updated.admissions).single { it.instance == prepared.instance && it.confirmed }
        val alias = updated.peers.singleOrNull { it.id == confirmed.remotePeer }?.alias
        return toGrantSnapshot(confirmed, domain, alias)
    }

    override fun prepareLeaveOldDomainConfirmation(expectedOldDomainId: String): LeaveDomainConfirmationReceipt {
        val healthy = requireHealthyStore()
        val current = healthy.getSnapshot()
        val domain = checkNotNull(current.trustDomain) { "Expected old domain ID does not match the active trust domain." }
        check(domain.id == expectedOldDomainId) { "Expected old domain ID does not match the active trust domain." }
        val receipt = LeaveDomainConfirmationReceipt(UUID.randomUUID(), domain.id, current.revision)
        synchronized(gate) {
            if (leaveConfirmations.size >= 16) leaveConfirmations.clear()
            leaveConfirmations[receipt.confirmationId] = receipt
        }
        return receipt
    }

    override fun leaveOldDomainAndInitializeNewDomain(confirmation: LeaveDomainConfirmationReceipt): TrustedDomainAnchorSnapshot {
        val healthy = requireHealthyStore()
        synchronized(gate) {
            val issued = leaveConfirmations.remove(confirmation.confirmationId)
            check(issued == confirmation) { "Explicit single-use local domain-exit confirmation is required." }
        }
        val current = healthy.getSnapshot()
        check(current.revision == confirmation.expectedLocalRevision) {
            "Local trust state changed after preparing domain-exit confirmation."
        }
        check(protocolSessions().none { it.phase == ProtocolSessionPhase.Authenticated || it.phase == ProtocolSessionPhase.Recovering }) {
            "Close active protocol sessions before leaving the current trust domain."
        }
        val created = healthy.leaveOldDomainAndInitializeNewDomain(confirmation.expectedOldDomainId)
        return toAnchor(created, healthy.localMatchesDomainRoot())
    }

    override fun authorizeCrossDeviceTransfer(sessionId: SessionId, kind: TrustTransferPayloadKind): TrustTransferConsentReceipt {
        requireHealthyStore()
        require(sessionId.value.isNotBlank()) { "Valid authenticated session ID is required." }
        val receipt = TrustTransferConsentReceipt(UUID.randomUUID(), sessionId, kind, Instant.now().plusSeconds(300))
        synchronized(gate) {
            if (transferConsents.size >= 32) transferConsents.clear()
            transferConsents[receipt.consentId] = receipt
        }
        return receipt
    }

    override suspend fun sendEncryptedBackup(
        channelFactory: IChannelFactory,
        consent: TrustTransferConsentReceipt,
        encryptedEnvelope: ByteArray,
    ) {
        requireHealthyStore()
        synchronized(gate) {
            val issued = transferConsents.remove(consent.consentId)
            check(issued == consent) { "Explicit single-use user transfer consent is required." }
        }
        check(Instant.now().isBefore(consent.expiresAt)) { "Cross-device backup transfer consent expired." }
        TrustPassphraseBackup.inspectEnvelopeHeader(consent.kind, encryptedEnvelope)

        val frame = ByteArray(5 + encryptedEnvelope.size)
        frame[0] = if (consent.kind == TrustTransferPayloadKind.ConfigurationBackup) 1 else 2
        ByteBuffer.wrap(frame, 1, 4).order(ByteOrder.LITTLE_ENDIAN).putInt(encryptedEnvelope.size)
        System.arraycopy(encryptedEnvelope, 0, frame, 5, encryptedEnvelope.size)

        val lease = channelFactory.open(transferChannel, transferCapability, ChannelFlowDirection.SendOnly)
        try {
            check(lease.sessionId == consent.sessionId) { "Channel factory session does not match consented transfer session." }
            lease.send(frame)
        } finally {
            withContext(NonCancellable) { lease.release() }
        }
    }

    override suspend fun receiveEncryptedBackup(
        channelFactory: IChannelFactory,
        expectedKind: TrustTransferPayloadKind,
        userAcceptedReceive: Boolean,
    ): ByteArray {
        requireHealthyStore()
        check(userAcceptedReceive) { "Receiving a cross-device trust backup requires explicit local user consent." }

        val lease = channelFactory.open(transferChannel, transferCapability, ChannelFlowDirection.ReceiveOnly)
        try {
            val payload = lease.receive().firstOrNull()
                ?: throw IOException("Cross-device backup transfer channel closed before delivering an envelope.")
            if (payload.size < 5 || payload.size > 5 + TrustPassphraseBackup.maxEnvelopeBytes) {
                throw IOException("Received backup transfer frame is outside bounded envelope limits.")
            }
            val expectedTag: Byte = if (expectedKind == TrustTransferPayloadKind.ConfigurationBackup) 1 else 2
            if (payload[0] != expectedTag) {
                throw IOException("Received backup transfer payload kind does not match user expectation.")
            }
            val declaredLength = ByteBuffer.wrap(payload, 1, 4).order(ByteOrder.LITTLE_ENDIAN).int
            if (declaredLength != payload.size - 5) {
                throw IOException("Received backup transfer frame length mismatch.")
            }
            val envelope = payload.copyOfRange(5, payload.size)
            TrustPassphraseBackup.inspectEnvelopeHeader(expectedKind, envelope)
            return envelope
        } finally {
            withContext(NonCancellable) { lease.release() }
        }
    }

    private fun buildSnapshot(): TrustDomainViewSnapshot {
        val observed = buildObservedCandidates()
        val active = buildActiveSessions()

        if (diagnosticCode != null || store == null) {
            return TrustDomainViewSnapshot(
                revision = 0,
                health = TrustProfileHealthState.DiagnosticCorrupted,
                diagnosticCode = diagnosticCode ?: "STATE_UNAVAILABLE",
                localPeer = null,
                domain = null,
                trustedGrants = emptyList(),
                rememberedPeers = emptyList(),
                revokedPeers = emptyList(),
                activeSessions = active,
                observedCandidates = observed,
                recoverability = TrustRecoverabilitySnapshot(
                    kind = TrustRecoverabilityKind.Unavailable,
                    hasTrustDomain = false,
                    localIsDomainAdmin = false,
                    canExportConfiguration = false,
                    hasActiveRecoveryAuthority = false,
                    activeRecoveryRevision = null,
                    canRecoverExistingDomain = false,
                    allCredentialsLostRequiresNewDomain = false,
                ),
                backupReminder = TrustBackupReminderSnapshot(TrustBackupReminderState.NotApplicable),
                pendingConfigurationReview = null,
            )
        }

        val state: NextCoreStateSnapshot
        val isAdmin: Boolean
        val recoverability: TrustRecoverabilitySnapshot
        val reminder: TrustBackupReminderSnapshot
        try {
            state = store.getSnapshot()
            isAdmin = store.localMatchesDomainRoot()
            recoverability = store.getTrustRecoverability()
            reminder = store.getBackupReminderSnapshot()
        } catch (_: IllegalStateException) {
            return TrustDomainViewSnapshot(
                revision = 0,
                health = TrustProfileHealthState.DiagnosticCorrupted,
                diagnosticCode = "STATE_POISONED_OR_CLOSED",
                localPeer = null,
                domain = null,
                trustedGrants = emptyList(),
                rememberedPeers = emptyList(),
                revokedPeers = emptyList(),
                activeSessions = active,
                observedCandidates = observed,
                recoverability = TrustRecoverabilitySnapshot(
                    kind = TrustRecoverabilityKind.Unavailable,
                    hasTrustDomain = false,
                    localIsDomainAdmin = false,
                    canExportConfiguration = false,
                    hasActiveRecoveryAuthority = false,
                    activeRecoveryRevision = null,
                    canRecoverExistingDomain = false,
                    allCredentialsLostRequiresNewDomain = false,
                ),
                backupReminder = TrustBackupReminderSnapshot(TrustBackupReminderState.NotApplicable),
                pendingConfigurationReview = null,
            )
        }

        val aliases = state.peers.associate { it.id to it.alias }
        val domainAnchor = state.trustDomain?.let { toAnchor(it, isAdmin) }
        val grants = state.admissions.orEmpty()
            .filter { it.confirmed }
            .map { toGrantSnapshot(it, state.trustDomain, aliases[it.remotePeer]) }
            .sortedWith(compareBy({ it.peerId.value }, { it.grantRevision }))
        val remembered = state.peers
            .filter { it.policy == RememberedPeerPolicy.Remembered }
            .map { PeerId.parse(it.id) }
            .sortedBy { it.value }
        val revoked = state.peers
            .filter { it.policy == RememberedPeerPolicy.Revoked }
            .map { PeerId.parse(it.id) }
            .sortedBy { it.value }
        val health = if (state.trustDomain == null && state.admissions.isNullOrEmpty() && state.peers.isEmpty()) {
            TrustProfileHealthState.Uninitialized
        } else {
            TrustProfileHealthState.Healthy
        }

        return TrustDomainViewSnapshot(
            revision = state.revision,
            health = health,
            diagnosticCode = null,
            localPeer = PeerId.parse(state.localPeer),
            domain = domainAnchor,
            trustedGrants = Collections.unmodifiableList(grants),
            rememberedPeers = Collections.unmodifiableList(remembered),
            revokedPeers = Collections.unmodifiableList(revoked),
            activeSessions = active,
            observedCandidates = observed,
            recoverability = recoverability,
            backupReminder = reminder,
            pendingConfigurationReview = state.pendingTrustImport?.let(::toPendingReview),
        )
    }

    private fun buildObservedCandidates(): List<TrustObservedCandidateProjection> =
        Collections.unmodifiableList(
            peerDirectory().observations.map {
                TrustObservedCandidateProjection(it.id, it.provider, it.endpoint, it.advertisedName, it.claimedPeer)
            }
        )

    private fun buildActiveSessions(): List<TrustActiveSessionProjection> {
        val protocol = protocolSessions()
        val topology = sessionTopology().sessions.associate { it.id to it.businesses.size }
        return Collections.unmodifiableList(
            protocol
                .filter { it.phase == ProtocolSessionPhase.Authenticated || it.phase == ProtocolSessionPhase.Recovering }
                .map {
                    TrustActiveSessionProjection(
                        sessionId = it.binding.sessionId,
                        remotePeer = it.binding.expectedPeer,
                        isAuthenticated = it.phase == ProtocolSessionPhase.Authenticated,
                        isRecovering = it.phase == ProtocolSessionPhase.Recovering,
                        activeChannelCount = topology[it.binding.sessionId] ?: 0,
                    )
                }
                .sortedBy { it.sessionId.value }
        )
    }

    private fun buildImportDiff(
        local: NextCoreStateSnapshot,
        candidate: TrustConfigurationSnapshot,
        preview: TrustImportPreview,
        digest: String?,
    ): TrustImportDiffSnapshot {
        val disposition = when (preview.disposition) {
            TrustImportDisposition.ForeignDomain -> TrustImportDispositionKind.ForeignDomain
            TrustImportDisposition.StaleSource -> TrustImportDispositionKind.StaleSource
            TrustImportDisposition.PendingVerification -> TrustImportDispositionKind.PendingReview
        }
        val localRevoked = local.peers.filter { it.policy == RememberedPeerPolicy.Revoked }.map { it.id }.toSet()
        val localConfirmedKeys = local.admissions.orEmpty()
            .filter { it.confirmed }
            .groupBy { it.remotePeer }
            .mapValues { (_, list) -> list.last().publicKey }

        val newlyObservedRevocations = candidate.revokedPeers
            .filter { it !in localRevoked && it != local.localPeer }
            .sorted()
            .map(PeerId::parse)

        val conflicts = candidate.peers
            .filter { p ->
                p.peerId in localRevoked ||
                    (localConfirmedKeys[p.peerId] != null && localConfirmedKeys[p.peerId] != p.publicKey)
            }
            .map { PeerId.parse(it.peerId) }
            .distinct()
            .sortedBy { it.value }

        return TrustImportDiffSnapshot(
            disposition = disposition,
            backupDigest = digest,
            sourcePeer = PeerId.parse(candidate.sourcePeer),
            sourceRevision = candidate.sourceRevision,
            pendingReviewPeers = Collections.unmodifiableList(preview.pendingPeers.map(PeerId::parse)),
            preservedLocalRevocations = Collections.unmodifiableList(preview.blockedRevokedPeers.map(PeerId::parse)),
            newlyObservedRevocations = Collections.unmodifiableList(newlyObservedRevocations),
            conflictingPeers = Collections.unmodifiableList(conflicts),
        )
    }

    private fun toAnchor(domain: StoredTrustDomain, localIsAdmin: Boolean) = TrustedDomainAnchorSnapshot(
        domainId = domain.id,
        authorityPeer = PeerId.parse(domain.authorityPeer),
        rootPublicKeyHex = domain.publicKey,
        rootRevision = domain.rootRevision,
        localHasRootAuthority = localIsAdmin,
    )

    private fun toGrantSnapshot(admission: StoredAdmission, domain: StoredTrustDomain?, alias: String?): TrustedPeerGrantSnapshot {
        val issuer = admission.issuerPeer ?: domain?.authorityPeer ?: admission.localPeer
        return TrustedPeerGrantSnapshot(
            peerId = PeerId.parse(admission.remotePeer),
            identityAlgorithm = admission.identityAlgorithm,
            publicKeyHex = admission.publicKey,
            alias = alias,
            issuerPeer = PeerId.parse(issuer),
            grantRevision = admission.grantRevision,
            permissionDigest = admission.permissionDigest,
            isDelegated = admission.issuerPeer != null,
            recoveryRevision = admission.recoveryRevision,
        )
    }

    private fun toPendingReview(pending: PendingTrustConfigurationImport) = TrustPendingReviewSnapshot(
        backupDigest = pending.backupDigest,
        sourcePeer = PeerId.parse(pending.sourcePeer),
        sourceRevision = pending.sourceRevision,
        pendingPeers = Collections.unmodifiableList(pending.pendingPeers.map(PeerId::parse)),
    )

    private fun toDocumentSnapshot(snapshot: TrustConfigurationSnapshot, localIsAdmin: Boolean) = TrustConfigurationDocumentSnapshot(
        schemaVersion = snapshot.schemaVersion,
        sourcePeer = PeerId.parse(snapshot.sourcePeer),
        sourceRevision = snapshot.sourceRevision,
        domain = toAnchor(snapshot.domain, localIsAdmin),
        peers = Collections.unmodifiableList(snapshot.peers.map {
            TrustConfigurationPeerEntry(PeerId.parse(it.peerId), it.identityAlgorithm, it.publicKey, it.alias)
        }),
        grants = Collections.unmodifiableList(snapshot.grants.map {
            TrustConfigurationGrantEntry(PeerId.parse(it.peerId), PeerId.parse(it.issuerPeer), it.revision, it.permissionDigest)
        }),
        revokedPeers = Collections.unmodifiableList(snapshot.revokedPeers.map(PeerId::parse)),
    )

    private fun sha256Hex(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }

    private fun tryGetHealthyStore(): NextCoreStateStore? {
        check(!closed) { "TrustDomainService is closed" }
        return if (diagnosticCode == null) store else null
    }

    private fun requireHealthyStore(): NextCoreStateStore {
        check(!closed) { "TrustDomainService is closed" }
        if (diagnosticCode != null || store == null) {
            throw IllegalStateException("Trust store is in diagnostic read-only state (${diagnosticCode ?: "STATE_UNAVAILABLE"}); silent regeneration is forbidden.")
        }
        return store
    }

    override fun close() {
        synchronized(gate) {
            if (closed) return
            closed = true
            stagedImports.clear()
            leaveConfirmations.clear()
            transferConsents.clear()
        }
        store?.removeChangeListener(storeListener)
        updates.close()
    }

    private class ReadOnlyDirectoryView(private val owner: TrustDomainService) : ITrustDomainDirectory {
        override fun getSnapshot(): TrustDomainViewSnapshot = owner.getSnapshot()
        override fun getRecoverability(): TrustRecoverabilitySnapshot = owner.getRecoverability()
    }

    private class BorrowedRecoveryCommands(private val owner: TrustDomainService) : ITrustRecoveryCommands {
        override fun getSnapshot(): TrustDomainViewSnapshot = owner.getSnapshot()
        override fun subscribe(observer: ITrustSnapshotObserver): AutoCloseable = owner.subscribe(observer)
        override fun initializeFirstTrustDomain(): TrustedDomainAnchorSnapshot = owner.initializeFirstTrustDomain()
        override fun dismissBackupReminder(): TrustBackupReminderSnapshot = owner.dismissBackupReminder()
        override fun captureConfigurationSnapshot(): TrustConfigurationDocumentSnapshot = owner.captureConfigurationSnapshot()
        override fun exportConfigurationBackup(passphrase: TrustSecretPassphrase, kdfIterations: Int): ByteArray =
            owner.exportConfigurationBackup(passphrase, kdfIterations)
        override fun verifyConfigurationBackup(encryptedEnvelope: ByteArray, passphrase: TrustSecretPassphrase): TrustConfigurationDocumentSnapshot =
            owner.verifyConfigurationBackup(encryptedEnvelope, passphrase)
        override fun stageConfigurationBackupImport(encryptedEnvelope: ByteArray, passphrase: TrustSecretPassphrase): StagedTrustBackupReceipt =
            owner.stageConfigurationBackupImport(encryptedEnvelope, passphrase)
        override fun commitConfigurationBackupImport(staged: StagedTrustBackupReceipt): TrustPendingReviewSnapshot =
            owner.commitConfigurationBackupImport(staged)
        override fun registerOrRotateRecoveryBundle(passphrase: TrustSecretPassphrase, kdfIterations: Int): ExportedIdentityRecoveryBundle =
            owner.registerOrRotateRecoveryBundle(passphrase, kdfIterations)
        override fun revokeRecoveryCredentials(expectedRecoveryRevision: Long) =
            owner.revokeRecoveryCredentials(expectedRecoveryRevision)
        override fun authorizeNewBoundKeyWithRecoveryBundle(
            encryptedRecoveryBundle: ByteArray,
            passphrase: TrustSecretPassphrase,
            newBoundDeviceClaim: TrustPreparedRecoveryClaim,
        ): TrustedPeerGrantSnapshot = owner.authorizeNewBoundKeyWithRecoveryBundle(encryptedRecoveryBundle, passphrase, newBoundDeviceClaim)
        override fun prepareLeaveOldDomainConfirmation(expectedOldDomainId: String): LeaveDomainConfirmationReceipt =
            owner.prepareLeaveOldDomainConfirmation(expectedOldDomainId)
        override fun leaveOldDomainAndInitializeNewDomain(confirmation: LeaveDomainConfirmationReceipt): TrustedDomainAnchorSnapshot =
            owner.leaveOldDomainAndInitializeNewDomain(confirmation)
        override fun authorizeCrossDeviceTransfer(sessionId: SessionId, kind: TrustTransferPayloadKind): TrustTransferConsentReceipt =
            owner.authorizeCrossDeviceTransfer(sessionId, kind)
        override suspend fun sendEncryptedBackup(
            channelFactory: IChannelFactory,
            consent: TrustTransferConsentReceipt,
            encryptedEnvelope: ByteArray,
        ) = owner.sendEncryptedBackup(channelFactory, consent, encryptedEnvelope)
        override suspend fun receiveEncryptedBackup(
            channelFactory: IChannelFactory,
            expectedKind: TrustTransferPayloadKind,
            userAcceptedReceive: Boolean,
        ): ByteArray = owner.receiveEncryptedBackup(channelFactory, expectedKind, userAcceptedReceive)
    }
}
