using System.Text.Json.Serialization;

namespace MoDi.State;

/// <summary>The local domain's first authority anchor. This record contains no secret or live permissions.</summary>
public sealed record StoredTrustDomain(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string AuthorityPeer,
    [property: JsonRequired] string PublicKey,
    [property: JsonRequired] long RootRevision)
{
    internal bool IsValid(string devicePeer) => Id != Guid.Empty && RootRevision == 1 &&
        AuthorityPeer != devicePeer && IsKey(AuthorityPeer) && IsKey(PublicKey);

    internal byte[] EnrollmentMessage(StoredAdmission admission)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("MoDi.NextCore2.DomainEnrollment.1"u8);
        writer.Write(Id.ToByteArray(bigEndian: true));
        writer.Write(RootRevision);
        writer.Write(Convert.FromHexString(AuthorityPeer));
        writer.Write(Convert.FromHexString(admission.Instance));
        writer.Write(Convert.FromHexString(admission.LogicalSession));
        writer.Write(Convert.FromHexString(admission.LocalPeer));
        writer.Write(Convert.FromHexString(admission.RemotePeer));
        writer.Write((ushort)admission.IdentityAlgorithm);
        writer.Write(Convert.FromHexString(admission.PublicKey));
        writer.Write(Convert.FromHexString(admission.BindingDigest));
        writer.Write(Convert.FromHexString(admission.MechanismDigest));
        writer.Write(Convert.FromHexString(admission.Authorization));
        writer.Write(admission.GrantRevision);
        writer.Write(Convert.FromHexString(admission.GrantDeadline));
        writer.Write(Convert.FromHexString(admission.PermissionDigest));
        return buffer.ToArray();
    }

    internal byte[] DelegationMessage(StoredAdmission admission, ReadOnlySpan<byte> issuerKey) =>
        [.. "MoDi.NextCore2.DomainDelegation.1"u8, .. issuerKey, .. EnrollmentMessage(admission)];

    private static bool IsKey(string? value) => value?.Length == 64 &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');
}
