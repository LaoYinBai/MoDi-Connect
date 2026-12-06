using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Local authority for explicitly confirmed QR/SAS/PAKE admission and authorized reconnect.</summary>
public interface IProtocolAdmissionAuthority
{
    byte[] ReadPublicKey();
    byte[] Sign(byte[] publicKey, ReadOnlyMemory<byte> exactMessage);
    bool ConsumeInvitation(ProtocolInvitationUse use, long nowUnixSeconds);
    long? Evaluate(PeerId verifiedPeer);
    long? Evaluate(PeerId verifiedPeer, byte entry, ProtocolAuthorizationMode mode) =>
        entry == 1 && mode == ProtocolAuthorizationMode.LongTerm ? Evaluate(verifiedPeer) : null;
    /// <summary>Stage durable evidence. The returned function commits it after joint Ready and returns a live policy check.</summary>
    Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence);
    Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence, byte entry) => Stage(evidence);
    /// <summary>Stages an in-memory fixed-24h temporary authorization, bound at joint Ready.</summary>
    Action? StageTemporary(ProtocolAdmissionEvidence evidence, byte entry, Action<Func<bool>, Func<ulong?>> bindLifetime) => null;
    /// <summary>Resolves a confirmed durable admission for authorized recovery without re-scanning QR.</summary>
    ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession = null) => null;
    ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession, ProtocolAuthorizationMode? requiredMode) =>
        requiredMode is null or ProtocolAuthorizationMode.LongTerm ? ResolveReconnect(expectedPeer, logicalSession) : null;
    /// <summary>Verifies and binds live revocation tracking to an existing confirmed durable admission.</summary>
    Func<Func<bool>>? StageReconnect(ProtocolConfirmedAdmission admission) => null;
    /// <summary>Stamps/re-binds the fixed 24-hour temporary deadline on verified reconnect without extending an existing cutoff.</summary>
    Action? StageTemporaryReconnect(ProtocolConfirmedAdmission admission, Func<ulong> nowUs, Action<Func<bool>, Func<ulong?>> bindLifetime) => null;
    /// <summary>Resolves an active local PAKE verification window matching the exact registration and allowed mode.</summary>
    ProtocolPakeVerifierBinding? ResolvePakeVerifier(string registrationId, ProtocolAuthorizationMode mode) => null;
    void RegisterSasPrompt(ProtocolSasConfirmationProposal proposal) { }
    void RemoveSasPrompt(Guid promptId) { }
}

public sealed record ProtocolConfirmedAdmission(
    string LogicalSession,
    PeerId VerifiedPeer,
    int IdentityAlgorithm,
    string PublicKey,
    string Authorization,
    long Revision,
    string Deadline,
    string PermissionDigest,
    ProtocolAuthorizationMode Mode = ProtocolAuthorizationMode.LongTerm);

public sealed record ProtocolInvitationUse(
    string Id,
    PeerId VerifiedPeer,
    string Attempt,
    string BindingDigest,
    long ExpiresAtUnixSeconds,
    ProtocolAuthorizationMode Mode = ProtocolAuthorizationMode.LongTerm);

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

public sealed record ProtocolPakeUse(
    PeerId VerifiedPeer,
    string RegistrationId,
    string Attempt,
    string BindingDigest);

public sealed record ProtocolPakeVerifierBinding(
    ReadOnlyMemory<byte> Parameters,
    ProtocolAuthorizationMode AllowedMode,
    Func<ProtocolPakeUse, string, Action<ReadOnlyMemory<byte>>, bool> TryBorrowVerifier);

public sealed record ProtocolSasConfirmationProposal(
    Guid PromptId,
    PeerId VerifiedPeer,
    (int First, int Second, int Third) Digits,
    ProtocolAuthorizationMode Mode,
    bool Incoming,
    Func<bool, CancellationToken, Task<bool>> RespondAsync);
