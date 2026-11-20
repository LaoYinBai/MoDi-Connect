namespace MoDi.State;

/// <summary>Current capture and recovery capabilities of this protected profile.</summary>
public enum TrustBackupAvailability
{
    Unavailable,
    ConfigurationOnly
}

public sealed record TrustConfigurationPeer(string PeerId, int IdentityAlgorithm, string PublicKey, string? Alias);

public sealed record TrustConfigurationGrant(string PeerId, string IssuerPeer, long Revision, string PermissionDigest);

/// <summary>Local configuration evidence. Importing these records cannot establish a live identity or grant.</summary>
public sealed record TrustConfigurationSnapshot(int SchemaVersion, string SourcePeer, long SourceRevision,
    StoredTrustDomain Domain, IReadOnlyList<TrustConfigurationPeer> Peers, IReadOnlyList<TrustConfigurationGrant> Grants,
    IReadOnlyList<string> RevokedPeers);

public enum TrustImportDisposition { ForeignDomain, StaleSource, PendingVerification }

public sealed record TrustImportPreview(TrustImportDisposition Disposition, IReadOnlyList<string> PendingPeers,
    IReadOnlyList<string> BlockedRevokedPeers);
