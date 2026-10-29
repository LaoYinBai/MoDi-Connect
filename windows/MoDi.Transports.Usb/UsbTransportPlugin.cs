using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Usb;

/// <summary>Restart-only Windows USB root. Initialization does not enumerate, connect, spawn a process or touch a daemon.
/// Every pending query and returned service stream remains owned until its actual termination.</summary>
public sealed class UsbTransportPlugin : IPlugin, ITransport, ITransportConnector
{
    private readonly object _gate = new();
    private readonly UsbAdbConnector _connector;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<TaskCompletionSource> _pending = [];
    private readonly HashSet<OwnedConnection> _owned = [];
    private Task? _stop;
    private bool _initialized;
    public UsbTransportPlugin(int serverPort, int expectedServerVersion) => _connector = new(serverPort, expectedServerVersion);
    public TransportProviderDescriptor Descriptor => _connector.Descriptor;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("builtin.transport.usb"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.5",
        Deployment = PluginDeployment.SingleEnd, Roles = [PluginRole.Transport], ProvidedCapabilities = [CapabilityId.Parse("transport.usb")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialized || _stop != null) throw new InvalidOperationException("USB provider cannot be reinitialized");
            context.Resources.Defer(() => new ValueTask(Stop())); _initialized = true;
        }
        return Task.CompletedTask;
    }
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource linked;
        lock (_gate)
        {
            if (!_initialized || _stop != null || _pending.Count + _owned.Count >= 128) throw new InvalidOperationException("USB provider unavailable or budget exceeded");
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token); _pending.Add(completion);
        }
        using (linked)
        try
        {
            var raw = await _connector.ConnectAsync(request, linked.Token).ConfigureAwait(false);
            var owned = new OwnedConnection(this, raw); bool closing;
            lock (_gate) { _owned.Add(owned); closing = _stop != null; }
            if (closing || linked.IsCancellationRequested || owned.State != TransportConnectionState.Connected)
            {
                await owned.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested(); throw new InvalidOperationException("Late or closed USB stream");
            }
            return owned;
        }
        finally { lock (_gate) _pending.Remove(completion); completion.TrySetResult(); }
    }
    public Task ReleaseAsync(CancellationToken cancellationToken)
    { var stopping = Stop(); return cancellationToken.CanBeCanceled ? stopping.WaitAsync(cancellationToken) : stopping; }
    private Task Stop()
    {
        lock (_gate)
        {
            if (_stop != null) return _stop;
            var pending = _pending.Select(item => item.Task).ToArray(); var existing = _owned.ToArray();
            return _stop = Task.Run(async () =>
            {
                var failures = new List<Exception>();
                try { _lifetime.Cancel(); } catch (Exception error) { failures.Add(error); }
                var closes = existing.ToDictionary(item => item, item => item.CloseAsync(CancellationToken.None));
                await Task.WhenAll(pending).ConfigureAwait(false);
                OwnedConnection[] children; lock (_gate) children = _owned.ToArray();
                foreach (var child in children) if (!closes.ContainsKey(child)) closes.Add(child, child.CloseAsync(CancellationToken.None));
                foreach (var close in closes.Values) try { await close.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                if (failures.Count != 0) throw new AggregateException("USB cleanup did not converge", failures);
                _lifetime.Dispose();
            });
        }
    }
    private sealed class OwnedConnection(UsbTransportPlugin owner, ITransportConnection connection) : ITransportConnection
    {
        private readonly object _gate = new(); private Task? _close;
        public ConnectionId Id => connection.Id;
        public TransportProviderDescriptor Descriptor => connection.Descriptor;
        public TransportConnectionState State => connection.State;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => connection.SendAsync(payload, cancellationToken);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => connection.ReceiveAsync(cancellationToken);
        public Task CloseAsync(CancellationToken cancellationToken)
        {
            Task operation;
            lock (_gate) operation = _close ??= Task.Run(async () =>
            {
                await connection.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                if (connection.State != TransportConnectionState.Closed) throw new IOException("USB stream did not confirm Closed");
                lock (owner._gate) owner._owned.Remove(this);
            });
            return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation;
        }
    }
}
