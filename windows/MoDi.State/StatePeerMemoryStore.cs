using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.Peers;

namespace MoDi.State;

/// <summary>One authoritative persistent policy; no independently mutable in-memory trust cache.</summary>
public sealed class StatePeerMemoryStore(NextCoreStateStore state) : IPeerMemoryStore
{
    public IReadOnlyList<KnownPeerSnapshot> GetPeers() => Array.AsReadOnly(state.GetSnapshot().Peers.OrderBy(peer => peer.Id, StringComparer.Ordinal)
        .Select(peer => new KnownPeerSnapshot(PeerId.Parse(peer.Id), peer.Alias,
            peer.Policy == RememberedPeerPolicy.Revoked ? PeerTrustState.Revoked : PeerTrustState.Remembered)).ToArray());
    public void Remember(PeerId id, string? alias) => state.Remember(id, alias);
    public void Revoke(PeerId id) => state.Revoke(id);
}
