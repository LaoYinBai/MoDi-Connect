using System;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Connectivity;
using MoDi.Peers;
using MoDi.Runtime;
using MoDi.State;

namespace MoDi.Desktop.Composition;

/// <summary>Trusted product assembly, outside the generic kernel. C01 registers real Peer/Session roots;
/// later takeover slices supply the remaining admitted plugins before production adoption.
/// Open performs profile I/O; native startup must execute/own it before mounting UI, not from a view.</summary>
internal sealed class NextCoreProductComposition : IAsyncDisposable
{
    private readonly object _gate = new();
    private Task? _shutdown;
    internal NextCoreStateStore State { get; }
    internal PeerDirectory Peers { get; }
    internal MoDi.Sessions.SessionRegistry Sessions { get; }
    internal MoDi.Sessions.ConnectionLeasePool Connections { get; }
    internal PluginRuntimeHost Host { get; }
    internal PeerId LocalPeer { get; }

    private NextCoreProductComposition(NextCoreStateStore state)
    {
        State = state; LocalPeer = PeerId.Parse(state.GetSnapshot().LocalPeer);
        Peers = new PeerDirectory(memory: new StatePeerMemoryStore(state));
        Sessions = new(LocalPeer); Connections = new(Sessions);
        Host = new PluginRuntimeHost([
            new(PeerDirectoryPlugin.Declaration, () => new PeerDirectoryPlugin(Peers)),
            new(MoDi.Sessions.SessionDirectoryPlugin.Declaration, () => new MoDi.Sessions.SessionDirectoryPlugin(Sessions, Connections)),
        ]);
    }
    internal static NextCoreProductComposition Open(string ownedProfileRoot)
    {
        var state = NextCoreStateStore.Open(ownedProfileRoot);
        try { return new(state); } catch { state.Dispose(); throw; }
    }
    internal Task InitializeAsync(CancellationToken token) => Host.InitializeAsync().WaitAsync(token);
    internal Task ShutdownAsync(CancellationToken token)
    {
        Task cleanup; lock (_gate) cleanup = _shutdown ??= ShutdownCoreAsync();
        return token.CanBeCanceled ? cleanup.WaitAsync(token) : cleanup;
    }
    private async Task ShutdownCoreAsync()
    {
        await Host.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
        // A failed plugin stop retains the writer lock: another owner must not reuse uncertain resources.
        State.Dispose();
    }
    public ValueTask DisposeAsync() => new(ShutdownAsync(CancellationToken.None));
}
