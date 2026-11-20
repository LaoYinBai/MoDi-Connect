using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace MoDi.State;

/// <summary>A local trust-root attestation of a recovery key or its revocation.</summary>
public sealed record StoredRecoveryAuthority(
    [property: JsonRequired] long Revision, [property: JsonRequired] string? PublicKey,
    [property: JsonRequired] string RootSignature)
{
    internal bool IsValid() => Revision > 0 && (PublicKey is null || StoredTrustDomain.IsFingerprint(PublicKey)) &&
        RootSignature is { Length: 128 } && RootSignature.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static byte[] Message(StoredTrustDomain domain, string localPeer, long revision, string? publicKey, long? stateRevision = null)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(stateRevision.HasValue ? "MoDi.NextCore2.RecoveryPossession.1"u8 : "MoDi.NextCore2.RecoveryRegistration.1"u8);
        writer.Write(Convert.FromHexString(domain.Id));
        writer.Write(domain.RootRevision);
        writer.Write(Convert.FromHexString(domain.PublicKey));
        writer.Write(Convert.FromHexString(localPeer));
        writer.Write(revision);
        writer.Write(publicKey is not null);
        if (publicKey is not null) writer.Write(Convert.FromHexString(publicKey));
        if (stateRevision is { } current) writer.Write(current);
        return output.ToArray();
    }

    internal static byte[] EnrollmentMessage(StoredTrustDomain domain, StoredAdmission admission, long revision)
    {
        Span<byte> epoch = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(epoch, revision);
        return [.. "MoDi.NextCore2.RecoveryEnrollment.1"u8, .. epoch, .. domain.EnrollmentMessage(admission)];
    }
}
