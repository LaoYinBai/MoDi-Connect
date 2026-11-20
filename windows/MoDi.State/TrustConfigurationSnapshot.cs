using System.Text.Json.Serialization;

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

/// <summary>Evidence awaiting review. The authenticated backup stays with the user.</summary>
public sealed record PendingTrustConfigurationImport(
    [property: JsonRequired] string BackupDigest, [property: JsonRequired] string SourcePeer,
    [property: JsonRequired] long SourceRevision, [property: JsonRequired] IReadOnlyList<string> PendingPeers)
{
    internal PendingTrustConfigurationImport WithoutPeer(string peer) =>
        this with { PendingPeers = Array.AsReadOnly(PendingPeers.Where(item => item != peer).ToArray()) };
}

public sealed class StagedTrustConfigurationImport
{
    internal StagedTrustConfigurationImport(NextCoreStateStore owner, long revision,
        PendingTrustConfigurationImport receipt, TrustImportPreview preview)
    { Owner = owner; Revision = revision; Receipt = receipt; Preview = preview; }

    internal NextCoreStateStore Owner { get; }
    internal long Revision { get; }
    internal PendingTrustConfigurationImport Receipt { get; }
    public TrustImportPreview Preview { get; }
}
