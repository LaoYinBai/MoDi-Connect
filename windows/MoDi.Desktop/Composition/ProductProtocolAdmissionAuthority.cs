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

    public ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession = null)
    {
        if (expectedPeer is null && string.IsNullOrEmpty(logicalSession)) return null;
        var current = state.GetSnapshot();
        if (current.TrustDomain is not null || current.Admissions is not { Count: > 0 } admissions) return null;
        var matched = admissions.LastOrDefault(item =>
            item.Confirmed && item.LocalPeer == current.LocalPeer && item.RemotePeer != current.LocalPeer &&
            item.IdentityAlgorithm == 1 && item.PublicKey.Length == 64 && item.GrantRevision > 0 &&
            (expectedPeer is not { } peer || item.RemotePeer == peer.Value) &&
            (logicalSession is null || item.LogicalSession == logicalSession) &&
            !current.Peers.Any(known => known.Id == item.RemotePeer && known.Policy == RememberedPeerPolicy.Revoked));
        return matched is null ? null : new(matched.LogicalSession, PeerId.Parse(matched.RemotePeer),
            matched.IdentityAlgorithm, matched.PublicKey, matched.Authorization, matched.GrantRevision,
            matched.GrantDeadline, matched.PermissionDigest);
    }

    public Func<Func<bool>>? StageReconnect(ProtocolConfirmedAdmission admission)
    {
        if (!IsReconnectCurrent(admission)) return null;
        return () =>
        {
            if (!IsReconnectCurrent(admission))
                throw new InvalidOperationException("Admission confirmation has no live authority");
            return () => IsReconnectCurrentSafe(admission);
        };
    }

    private bool IsReconnectCurrent(ProtocolConfirmedAdmission admission)
    {
        var current = state.GetSnapshot();
        return current.TrustDomain is null &&
            !current.Peers.Any(peer => peer.Id == admission.VerifiedPeer.Value && peer.Policy == RememberedPeerPolicy.Revoked) &&
            current.Admissions?.Any(item =>
                item.Confirmed && item.LocalPeer == current.LocalPeer &&
                item.LogicalSession == admission.LogicalSession &&
                item.RemotePeer == admission.VerifiedPeer.Value &&
                item.IdentityAlgorithm == admission.IdentityAlgorithm &&
                item.PublicKey == admission.PublicKey &&
                item.Authorization == admission.Authorization &&
                item.GrantRevision == admission.Revision &&
                item.GrantDeadline == admission.Deadline &&
                item.PermissionDigest == admission.PermissionDigest) == true;
    }

    private bool IsReconnectCurrentSafe(ProtocolConfirmedAdmission admission)
    {
        try { return IsReconnectCurrent(admission); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { return false; }
    }
}
