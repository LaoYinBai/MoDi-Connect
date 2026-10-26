using MoDi.App.Contracts.Connectivity;

namespace MoDi.App.Contracts.Plugins;

/// <summary>Runtime scope is independent of single-end/multi-end deployment requirements.</summary>
public abstract record BusinessScope
{
    private BusinessScope() { }

    public static LocalScope Local { get; } = new();

    public static PeerScope ForPeer(PeerId peerId)
    {
        if (!PeerId.TryParse(peerId.Value, out _))
            throw new ArgumentException("A peer scope requires an initialized peer identity.", nameof(peerId));
        return new PeerScope(peerId);
    }

    public sealed record LocalScope : BusinessScope
    {
        internal LocalScope() { }
    }

    public sealed record PeerScope : BusinessScope
    {
        internal PeerScope(PeerId peerId) => PeerId = peerId;
        public PeerId PeerId { get; }
    }
}
