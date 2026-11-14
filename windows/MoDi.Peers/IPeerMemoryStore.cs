using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;

namespace MoDi.Peers;

/// <summary>Host-only persistence port. Not exported through the ordinary plugin SDK/service resolver.</summary>
public interface IPeerMemoryStore
{
    IReadOnlyList<KnownPeerSnapshot> GetPeers();
    void Remember(PeerId id, string? alias);
    void Revoke(PeerId id);
}
internal sealed class InMemoryPeerMemoryStore : IPeerMemoryStore
{
    private readonly Dictionary<PeerId, string?> _peers = [];
    private readonly Dictionary<PeerId, PeerTrustState> _trust = [];
    public IReadOnlyList<KnownPeerSnapshot> GetPeers() => Array.AsReadOnly(_peers.OrderBy(item => item.Key.Value, StringComparer.Ordinal)
        .Select(item => new KnownPeerSnapshot(item.Key, item.Value, _trust[item.Key])).ToArray());
    public void Remember(PeerId id, string? alias)
    {
        if (_peers.Count >= 256 && !_peers.ContainsKey(id)) throw new InvalidOperationException("Peer budget exceeded");
        if (_trust.GetValueOrDefault(id) == PeerTrustState.Revoked) return;
        _peers[id] = alias; _trust[id] = PeerTrustState.Remembered;
    }
    public void Revoke(PeerId id) { if (_peers.ContainsKey(id)) _trust[id] = PeerTrustState.Revoked; }
}
