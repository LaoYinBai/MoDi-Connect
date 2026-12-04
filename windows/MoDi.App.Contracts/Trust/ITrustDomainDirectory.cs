using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Trust;

public enum TrustProfileHealthState
{
    Healthy,
    Uninitialized,
    DiagnosticCorrupted
}

public enum TrustBackupReminderState
{
    NotApplicable,
    PendingFirstBackup,
    Dismissed,
    Completed
}

public enum TrustRecoverabilityKind
{
    Unavailable,
    ConfigurationOnly,
    ConfigurationAndIdentityRecovery
}

public enum TrustImportDispositionKind
{
    ForeignDomain,
    StaleSource,
    PendingReview
}

public enum TrustTransferPayloadKind
{
    ConfigurationBackup,
    IdentityRecoveryBundle
}

/// <summary>Read-only domain root anchor. Contains no private key, recovery secret or session grant.</summary>
public sealed record TrustedDomainAnchorSnapshot(
    string DomainId,
    PeerId AuthorityPeer,
    string RootPublicKeyHex,
    long RootRevision,
    bool LocalHasRootAuthority);

/// <summary>Confirmed cryptographic long-term/domain grant. Distinct from local Remembered policy and live sessions.</summary>
public sealed record TrustedPeerGrantSnapshot(
    PeerId PeerId,
    int IdentityAlgorithm,
    string PublicKeyHex,
    string? Alias,
    PeerId IssuerPeer,
    long GrantRevision,
    string PermissionDigest,
    bool IsDelegated,
    long? RecoveryRevision = null);

/// <summary>Authoritative backend projection of live protocol session state; never derived from UI selection or Remembered policy.</summary>
public sealed record TrustActiveSessionProjection(
    SessionId SessionId,
    PeerId RemotePeer,
    bool IsAuthenticated,
    bool IsRecovering,
    int ActiveChannelCount);

/// <summary>Untrusted discovery observation fact. Name/endpoint changes or expiry never swap PeerId or alter TrustedPeerGrantSnapshot.</summary>
public sealed record TrustObservedCandidateProjection(
    Guid ObservationId,
    TransportProviderId Provider,
    TransportEndpoint Endpoint,
    string? AdvertisedName,
    PeerId? ClaimedPeer);

/// <summary>Distinguishes configuration-only capture from registered identity-recovery capability and full-loss new-domain guidance.</summary>
public sealed record TrustRecoverabilitySnapshot(
    TrustRecoverabilityKind Kind,
    bool HasTrustDomain,
    bool LocalIsDomainAdmin,
    bool CanExportConfiguration,
    bool HasActiveRecoveryAuthority,
    long? ActiveRecoveryRevision,
    bool CanRecoverExistingDomain,
    bool AllCredentialsLostRequiresNewDomain);

/// <summary>First-admin-binding proactive backup reminder state.</summary>
public sealed record TrustBackupReminderSnapshot(
    TrustBackupReminderState State,
    string? DomainId = null,
    long? PendingSinceRevision = null,
    long? LastCompletedRevision = null);

/// <summary>Staged/committed configuration review metadata; never grants authority or live authentication.</summary>
public sealed record TrustPendingReviewSnapshot(
    string BackupDigest,
    PeerId SourcePeer,
    long SourceRevision,
    IReadOnlyList<PeerId> PendingPeers);

/// <summary>Immutable read-only projection separating Trusted grants, Remembered policy, Active sessions and Observed candidates.</summary>
public sealed record TrustDomainViewSnapshot(
    long Revision,
    TrustProfileHealthState Health,
    string? DiagnosticCode,
    PeerId? LocalPeer,
    TrustedDomainAnchorSnapshot? Domain,
    IReadOnlyList<TrustedPeerGrantSnapshot> TrustedGrants,
    IReadOnlyList<PeerId> RememberedPeers,
    IReadOnlyList<PeerId> RevokedPeers,
    IReadOnlyList<TrustActiveSessionProjection> ActiveSessions,
    IReadOnlyList<TrustObservedCandidateProjection> ObservedCandidates,
    TrustRecoverabilitySnapshot Recoverability,
    TrustBackupReminderSnapshot BackupReminder,
    TrustPendingReviewSnapshot? PendingConfigurationReview);

/// <summary>Read-only public query service (trust.directory 0.1.0). Callers never obtain a writable backing store.</summary>
public interface ITrustDomainDirectory
{
    TrustDomainViewSnapshot GetSnapshot();
    TrustRecoverabilitySnapshot GetRecoverability();
}
