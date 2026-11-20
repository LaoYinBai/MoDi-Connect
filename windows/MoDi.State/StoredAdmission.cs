using System.Text.Json.Serialization;

namespace MoDi.State;

/// <summary>Evidence for a local first-pairing transaction. Durable confirmation does not grant recovery authority.</summary>
public sealed record StoredAdmission(
    [property: JsonRequired] string Instance,
    [property: JsonRequired] string LogicalSession,
    [property: JsonRequired] string LocalPeer,
    [property: JsonRequired] string RemotePeer,
    [property: JsonRequired] int IdentityAlgorithm,
    [property: JsonRequired] string PublicKey,
    [property: JsonRequired] string BindingDigest,
    [property: JsonRequired] string MechanismDigest,
    [property: JsonRequired] string Authorization,
    [property: JsonRequired] long GrantRevision,
    [property: JsonRequired] string GrantDeadline,
    [property: JsonRequired] string PermissionDigest,
    [property: JsonRequired] bool Confirmed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? IssuerPeer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RecoveryRevision = null)
{
    internal bool IsValid() =>
        IsHex(Instance, 32) && IsHex(LogicalSession, 32) && IsHex(LocalPeer, 64) &&
        IsHex(RemotePeer, 64) && LocalPeer != RemotePeer &&
        IdentityAlgorithm is >= 1 and <= ushort.MaxValue && PublicKey is { Length: >= 2 and <= 128 } &&
        PublicKey.Length % 2 == 0 && IsHex(PublicKey, PublicKey.Length) &&
        IsHex(BindingDigest, 64) && IsHex(MechanismDigest, 64) &&
        IsHex(Authorization, 32) && GrantRevision > 0 && IsHex(GrantDeadline, 16) &&
        IsHex(PermissionDigest, 64, allowZero: true) &&
        (IssuerPeer is null || IssuerPeer != LocalPeer && IssuerPeer != RemotePeer && IsHex(IssuerPeer, 64)) &&
        (RecoveryRevision is null || RecoveryRevision > 0 && IssuerPeer is null);

    private static bool IsHex(string? value, int count, bool allowZero = false) =>
        value?.Length == count && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        (allowZero || value.Any(c => c != '0'));
}

/// <summary>In-process handle for the host that staged this exact transaction.</summary>
public sealed class AdmissionJournalEntry
{
    internal AdmissionJournalEntry(NextCoreStateStore owner, StoredAdmission admission, AdmissionJournalEntry? issuer)
    {
        Owner = owner;
        Admission = admission;
        Issuer = issuer;
    }
    internal NextCoreStateStore Owner { get; }
    internal StoredAdmission Admission { get; }
    internal AdmissionJournalEntry? Issuer { get; }
    internal bool Confirmed { get; set; }
}
