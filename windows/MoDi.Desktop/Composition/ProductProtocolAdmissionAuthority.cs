using System;
using System.Linq;
using MoDi.App.Contracts.Connectivity;
using MoDi.Protocol.Adapter;
using MoDi.State;

namespace MoDi.Desktop.Composition;

internal sealed class ProductProtocolAdmissionAuthority(NextCoreStateStore state, ProtectedLocalIdentity identity)
    : IProtocolAdmissionAuthority
{
    public byte[] ReadPublicKey() => identity.ReadPublicKey();
    public byte[] Sign(byte[] publicKey, ReadOnlyMemory<byte> exactMessage) => identity.Sign(publicKey, exactMessage);

    public bool ConsumeInvitation(ProtocolInvitationUse use, long nowUnixSeconds) =>
        Evaluate(use.VerifiedPeer) is not null && state.TryConsumeQrInvitation(
            new(use.Id, use.VerifiedPeer.Value, use.Attempt, use.BindingDigest, 1, use.ExpiresAtUnixSeconds), nowUnixSeconds);

    public long? Evaluate(PeerId verifiedPeer)
    {
        var current = state.GetSnapshot();
        return current.TrustDomain is null &&
            !current.Peers.Any(peer => peer.Id == verifiedPeer.Value && peer.Policy == RememberedPeerPolicy.Revoked)
            ? Math.Max(1L, current.Revision) : null;
    }

    public Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence)
    {
        if (Evaluate(evidence.VerifiedPeer) is null) return null;
        var pending = state.StageLongTermAdmission(new(evidence.Instance, evidence.LogicalSession,
            evidence.LocalPeer.Value, evidence.VerifiedPeer.Value, evidence.IdentityAlgorithm, evidence.PublicKey,
            evidence.BindingDigest, evidence.MechanismDigest, evidence.Authorization, evidence.Revision,
            evidence.Deadline, evidence.PermissionDigest, false));
        return () =>
        {
            state.ConfirmLongTermAdmission(pending);
            return () => state.IsCurrentConfirmedAdmission(pending);
        };
    }
}
