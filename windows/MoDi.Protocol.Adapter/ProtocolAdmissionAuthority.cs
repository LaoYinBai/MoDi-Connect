using MoDi.App.Contracts.Connectivity;

namespace MoDi.Protocol.Adapter;

/// <summary>Local authority for explicitly confirmed QR admission and durable authorized reconnect.</summary>
public interface IProtocolAdmissionAuthority
{
    byte[] ReadPublicKey();
    byte[] Sign(byte[] publicKey, ReadOnlyMemory<byte> exactMessage);
    bool ConsumeInvitation(ProtocolInvitationUse use, long nowUnixSeconds);
    long? Evaluate(PeerId verifiedPeer);
    /// <summary>Stage durable evidence. The returned function commits it after joint Ready and returns a live policy check.</summary>
    Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence);
    /// <summary>Resolves a confirmed durable admission for authorized recovery without re-scanning QR.</summary>
    ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession = null) => null;
    /// <summary>Verifies and binds live revocation tracking to an existing confirmed durable admission.</summary>
    Func<Func<bool>>? StageReconnect(ProtocolConfirmedAdmission admission) => null;
}

public sealed record ProtocolConfirmedAdmission(
    string LogicalSession,
    PeerId VerifiedPeer,
    int IdentityAlgorithm,
    string PublicKey,
    string Authorization,
    long Revision,
    string Deadline,
    string PermissionDigest);

public sealed record ProtocolInvitationUse(string Id, PeerId VerifiedPeer, string Attempt, string BindingDigest, long ExpiresAtUnixSeconds);

public sealed record ProtocolAdmissionEvidence(
    string Instance,
    string LogicalSession,
    PeerId LocalPeer,
    PeerId VerifiedPeer,
    int IdentityAlgorithm,
    string PublicKey,
    string BindingDigest,
    string MechanismDigest,
    string Authorization,
    long Revision,
    string Deadline,
    string PermissionDigest);
