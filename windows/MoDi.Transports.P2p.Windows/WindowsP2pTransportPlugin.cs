using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.P2p.Windows;

/// <summary>Explicit Windows-client P2P root. A discovered opaque candidate is never connected until
/// native target dispatch calls Connect. Independent P2P UDP code only; no LAN or application protocol dependency.</summary>
public sealed class WindowsP2pTransportPlugin : IPlugin, ITransport, ITransportDiscovery, ITransportConnector
{
    private readonly object _gate = new(); private readonly IWindowsP2pPlatform _platform; private readonly P2pTransportPlugin _udp = new();
    private readonly CancellationTokenSource _lifetime = new(); private readonly Dictionary<string, string> _targets = []; private readonly HashSet<Connection> _owned = []; private readonly HashSet<IWindowsP2pPeer> _peers = [];
    private readonly HashSet<TaskCompletionSource> _pending = []; private bool _initialized; private Task? _stop;
    public WindowsP2pTransportPlugin() : this(new WindowsP2pPlatform()) { }
    internal WindowsP2pTransportPlugin(IWindowsP2pPlatform platform) => _platform = platform;
    public TransportProviderDescriptor Descriptor => _udp.Descriptor;
    public async Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); lock (_gate) { if (_initialized || _stop != null) throw new InvalidOperationException("P2P root cannot reinitialize"); }
        context.Resources.Defer(() => new ValueTask(StopAsync())); await _udp.InitializeAsync(context, token).ConfigureAwait(false); lock (_gate) _initialized = true;
    }
    public async Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken token)
    {
        using var linked = Begin(token, out var finished);
        try
        {
            var candidates = await _platform.DiscoverAsync(linked.Token).ConfigureAwait(false); linked.Token.ThrowIfCancellationRequested();
            var result = new List<TransportObservation>();
            lock (_gate)
            {
                if (_stop != null) throw new OperationCanceledException("P2P root closing");
                foreach (var candidate in candidates.Take(256))
                {
                    if (string.IsNullOrWhiteSpace(candidate.DeviceId)) continue;
                    var key = _targets.FirstOrDefault(pair => pair.Value == candidate.DeviceId).Key;
                    if (key == null) { if (_targets.Count >= 256) continue; key = Guid.NewGuid().ToString("N"); _targets.Add(key, candidate.DeviceId); }
                    result.Add(new(TransportEndpoint.Parse("wfd://" + key + "/udp/12345"), candidate.DisplayName));
                }
            }
            return Array.AsReadOnly(result.ToArray());
        }
        finally { Finish(finished); }
    }
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken token)
    {
        var match = System.Text.RegularExpressions.Regex.Match(request.Endpoint.Value ?? "", "\\Awfd://([0-9a-f]{32})/udp/([1-9][0-9]{0,4})\\z");
        if ((request.ExpectedPeer is { } expected && (!PeerId.TryParse(expected.Value, out _) || expected.Value.Any(char.IsControl))) ||
            (request.Intent == ConnectionIntent.TrustedReconnect && request.ExpectedPeer == null) || !match.Success || !int.TryParse(match.Groups[2].Value, out var port) || port > 65535 || request.Generation.Value <= 0 || !Enum.IsDefined(request.Intent)) throw new ArgumentException("Exact selected P2P endpoint required");
        string target; lock (_gate) target = _targets.TryGetValue(match.Groups[1].Value, out var selected) ? selected : throw new InvalidOperationException("P2P candidate is stale or unknown");
        using var linked = Begin(token, out var finished); IWindowsP2pPeer? peer = null; ITransportConnection? wire = null; Connection? owned = null;
        try
        {
            peer = await _platform.ConnectAsync(target, linked.Token).ConfigureAwait(false); lock (_gate) _peers.Add(peer); linked.Token.ThrowIfCancellationRequested();
            lock (_gate) if (_stop != null) throw new OperationCanceledException("P2P root stopped before UDP admission");
            wire = await _udp.ConnectAsync(request with { Endpoint = TransportEndpoint.Parse($"udp://{peer.RemoteIpv4}:{port}") }, linked.Token).ConfigureAwait(false);
            owned = new(this, wire, peer); lock (_gate) _owned.Add(owned);
            linked.Token.ThrowIfCancellationRequested(); lock (_gate) if (_stop != null) throw new OperationCanceledException("P2P root stopped");
            return owned;
        }
        catch (Exception opening)
        {
            try
            {
                if (owned != null) await owned.CloseAsync(default).ConfigureAwait(false);
                else { if (wire != null) await wire.CloseAsync(default).ConfigureAwait(false); if (peer != null) { await peer.DisposeAsync().ConfigureAwait(false); lock (_gate) _peers.Remove(peer); } }
            }
            catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
        finally { Finish(finished); }
    }
    private CancellationTokenSource Begin(CancellationToken token, out TaskCompletionSource finished)
    {
        lock (_gate)
        {
            if (!_initialized || _stop != null || _pending.Count >= 128) throw new InvalidOperationException("P2P root unavailable");
            finished = new(TaskCreationOptions.RunContinuationsAsynchronously); _pending.Add(finished); return CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        }
    }
    private void Finish(TaskCompletionSource finished) { lock (_gate) _pending.Remove(finished); finished.TrySetResult(); }
    public Task ReleaseAsync(CancellationToken token) { var stop = StopAsync(); return token.CanBeCanceled ? stop.WaitAsync(token) : stop; }
    private Task StopAsync()
    {
        lock (_gate) return _stop ??= Task.Run(async () => {
            await _lifetime.CancelAsync().ConfigureAwait(false); var udp = _udp.ReleaseAsync(default);
            Task[] pending; lock (_gate) pending = _pending.Select(item => item.Task).ToArray(); await Task.WhenAll(pending).ConfigureAwait(false);
            Connection[] owned; lock (_gate) owned = _owned.ToArray(); var errors = new List<Exception>();
            foreach (var connection in owned) try { await connection.CloseAsync(default).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            IWindowsP2pPeer[] peers; lock (_gate) peers = _peers.ToArray();
            foreach (var peer in peers) try { await peer.DisposeAsync().ConfigureAwait(false); lock (_gate) _peers.Remove(peer); } catch (Exception error) { errors.Add(error); }
            try { await udp.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("P2P native cleanup incomplete", errors); _lifetime.Dispose();
        });
    }
    private sealed class Connection(WindowsP2pTransportPlugin owner, ITransportConnection wire, IWindowsP2pPeer peer) : ITransportConnection
    {
        private readonly object _gate = new(); private Task? _close;
        public ConnectionId Id => wire.Id; public TransportProviderDescriptor Descriptor => wire.Descriptor;
        public TransportConnectionState State => _close != null ? wire.State : peer.IsConnected ? wire.State : TransportConnectionState.Failed;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) { if (!peer.IsConnected) throw new IOException("P2P physical link lost"); return wire.SendAsync(data, token); }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        { await foreach (var data in wire.ReceiveAsync(token).WithCancellation(token).ConfigureAwait(false)) { if (!peer.IsConnected) throw new IOException("P2P physical link lost"); yield return data; } }
        public Task CloseAsync(CancellationToken token)
        {
            Task close; lock (_gate) close = _close ??= Task.Run(async () => {
                var errors = new List<Exception>(); try { await wire.CloseAsync(default).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                try { await peer.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                if (errors.Count > 0) throw new AggregateException(errors); lock (owner._gate) { owner._owned.Remove(this); owner._peers.Remove(peer); }
            }); return token.CanBeCanceled ? close.WaitAsync(token) : close;
        }
    }
}
