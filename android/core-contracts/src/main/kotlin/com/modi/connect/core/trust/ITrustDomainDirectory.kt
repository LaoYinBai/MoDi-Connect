package com.modi.connect.core.trust

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.TransportProviderId
import java.util.UUID

enum class TrustProfileHealthState {
    Healthy,
    Uninitialized,
    DiagnosticCorrupted,
}

enum class TrustBackupReminderState {
    NotApplicable,
    PendingFirstBackup,
    Dismissed,
    Completed,
}

enum class TrustRecoverabilityKind {
    Unavailable,
    ConfigurationOnly,
    ConfigurationAndIdentityRecovery,
}

enum class TrustImportDispositionKind {
    ForeignDomain,
    StaleSource,
    PendingReview,
}

enum class TrustTransferPayloadKind {
    ConfigurationBackup,
    IdentityRecoveryBundle,
}

/** Read-only domain root anchor. Contains no private key, recovery secret or session grant. */
data class TrustedDomainAnchorSnapshot(
    val domainId: String,
    val authorityPeer: PeerId,
    val rootPublicKeyHex: String,
    val rootRevision: Long,
    val localHasRootAuthority: Boolean,
)

/** Confirmed cryptographic long-term/domain grant. Distinct from local Remembered policy and live sessions. */
data class TrustedPeerGrantSnapshot(
    val peerId: PeerId,
    val identityAlgorithm: Int,
    val publicKeyHex: String,
    val alias: String?,
    val issuerPeer: PeerId,
    val grantRevision: Long,
    val permissionDigest: String,
    val isDelegated: Boolean,
    val recoveryRevision: Long? = null,
)

/** Authoritative backend projection of live protocol session state; never derived from UI selection or Remembered policy. */
data class TrustActiveSessionProjection(
    val sessionId: SessionId,
    val remotePeer: PeerId,
    val isAuthenticated: Boolean,
    val isRecovering: Boolean,
    val activeChannelCount: Int,
)

/** Untrusted discovery observation fact. Name/endpoint changes or expiry never swap PeerId or alter TrustedPeerGrantSnapshot. */
data class TrustObservedCandidateProjection(
    val observationId: UUID,
    val provider: TransportProviderId,
    val endpoint: TransportEndpoint,
    val advertisedName: String?,
    val claimedPeer: PeerId?,
)

/** Distinguishes configuration-only capture from registered identity-recovery capability and full-loss new-domain guidance. */
data class TrustRecoverabilitySnapshot(
    val kind: TrustRecoverabilityKind,
    val hasTrustDomain: Boolean,
    val localIsDomainAdmin: Boolean,
    val canExportConfiguration: Boolean,
    val hasActiveRecoveryAuthority: Boolean,
    val activeRecoveryRevision: Long?,
    val canRecoverExistingDomain: Boolean,
    val allCredentialsLostRequiresNewDomain: Boolean,
)

/** First-admin-binding proactive backup reminder state. */
data class TrustBackupReminderSnapshot(
    val state: TrustBackupReminderState,
    val domainId: String? = null,
    val pendingSinceRevision: Long? = null,
    val lastCompletedRevision: Long? = null,
)

/** Staged/committed configuration review metadata; never grants authority or live authentication. */
data class TrustPendingReviewSnapshot(
    val backupDigest: String,
    val sourcePeer: PeerId,
    val sourceRevision: Long,
    val pendingPeers: List<PeerId>,
)

/** Immutable read-only projection separating Trusted grants, Remembered policy, Active sessions and Observed candidates. */
data class TrustDomainViewSnapshot(
    val revision: Long,
    val health: TrustProfileHealthState,
    val diagnosticCode: String?,
    val localPeer: PeerId?,
    val domain: TrustedDomainAnchorSnapshot?,
    val trustedGrants: List<TrustedPeerGrantSnapshot>,
    val rememberedPeers: List<PeerId>,
    val revokedPeers: List<PeerId>,
    val activeSessions: List<TrustActiveSessionProjection>,
    val observedCandidates: List<TrustObservedCandidateProjection>,
    val recoverability: TrustRecoverabilitySnapshot,
    val backupReminder: TrustBackupReminderSnapshot,
    val pendingConfigurationReview: TrustPendingReviewSnapshot?,
)

/** Read-only public query service (trust.directory 0.1.0). Callers never obtain a writable backing store. */
interface ITrustDomainDirectory {
    fun getSnapshot(): TrustDomainViewSnapshot
    fun getRecoverability(): TrustRecoverabilitySnapshot
}
