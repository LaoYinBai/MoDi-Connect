using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using System.Runtime.CompilerServices;

namespace MoDi.Transports.Lan;

/// <summary>Restart-only transport root. Initialization registers cleanup, never probes/connects.
/// Owns in-flight creations and returned connections until their actual close completes.</summary>
public sealed class LanTransportPlugin : IPlugin, ITransport, ITransportConnector, ITransportListener
{
    private readonly object _gate = new();
    private readonly ITransportConnector _connector;
    private readonly int _maximumConnections;
    private readonly HashSet<OwnedConnection> _owned = [];
    private readonly HashSet<TaskCompletionSource> _pending = [];
    private bool _initialized;
    private Task? _stop;
    private readonly (string Address, int Port)? _listen;
    private LanUdpListener? _listener;
    public int? ListeningPort { get { lock (_gate) return _listener?.Port; } }
    public TransportProviderDescriptor Descriptor { get; }
    internal int OwnedConnectionCount { get { lock (_gate) return _owned.Count + (_listener?.OwnedConnectionCount ?? 0); } }
    public LanTransportPlugin() : this(new LanUdpConnector()) { }
    public LanTransportPlugin(string listenAddress, int listenPort) : this(new LanUdpConnector())
    { _listen = (listenAddress, listenPort); }
    private LanTransportPlugin(LanUdpConnector connector) : this(connector, connector) { }
    internal LanTransportPlugin(ITransport transport, ITransportConnector connector, int maximumConnections = 128)
    {
        Descriptor = transport.Descriptor;
        if (Descriptor.Id != TransportProviderId.Parse("transport.lan") || maximumConnections is <= 0 or > 128) throw new ArgumentException("Invalid LAN provider/budget");
        _connector = connector; _maximumConnections = maximumConnections;
    }
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("builtin.transport.lan"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.5",
        Deployment = PluginDeployment.SingleEnd, Roles = [PluginRole.Transport], ProvidedCapabilities = [CapabilityId.Parse("transport.lan")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialized || _stop != null) throw new InvalidOperationException("LAN provider cannot be reinitialized");
            context.Resources.Defer(() => new ValueTask(Stop()));
            if (_listen is { } listen) _listener = new LanUdpListener(listen.Address, listen.Port, Descriptor.MaximumSendBytes);
            _initialized = true;
        }
        return Task.CompletedTask;
    }
    public async Task<ITransportConnection> ConnectAsync(TransportConnectRequest request, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_initialized || _stop != null || _owned.Count + _pending.Count >= _maximumConnections) throw new InvalidOperationException("LAN provider unavailable or budget exceeded");
            _pending.Add(completion);
        }
        try
        {
            var raw = await _connector.ConnectAsync(request, cancellationToken).ConfigureAwait(false);
            var owned = new OwnedConnection(this, raw); bool stopping;
            lock (_gate) { _owned.Add(owned); stopping = _stop != null; }
            if (stopping || cancellationToken.IsCancellationRequested || owned.Descriptor.Id != Descriptor.Id || owned.State != TransportConnectionState.Connected)
            {
                await owned.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested(); throw new InvalidOperationException("Late or incompatible LAN creation result");
            }
            return owned;
        }
        finally { lock (_gate) _pending.Remove(completion); completion.TrySetResult(); }
    }
    public Task ReleaseAsync(CancellationToken cancellationToken)
    { var stop = Stop(); return cancellationToken.CanBeCanceled ? stop.WaitAsync(cancellationToken) : stop; }
    private Task Stop()
    {
        lock (_gate)
        {
            if (_stop != null) return _stop;
            var pending = _pending.Select(item => item.Task).ToArray();
            var existing = _owned.ToArray();
            var listener = _listener;
            return _stop = Task.Run(async () =>
            {
                var operations = existing.ToDictionary(child => child, child => child.CloseAsync(CancellationToken.None));
                var listening = listener?.DisposeAsync().AsTask();
                await Task.WhenAll(pending).ConfigureAwait(false);
                OwnedConnection[] children; lock (_gate) children = _owned.ToArray();
                foreach (var child in children) if (!operations.ContainsKey(child)) operations.Add(child, child.CloseAsync(CancellationToken.None));
                var failures = new List<Exception>();
                foreach (var operation in operations.Values) { try { await operation.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); } }
                if (listening != null) try { await listening.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                if (failures.Count > 0) throw new AggregateException("LAN provider cleanup did not converge", failures);
            });
        }
    }
    public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LanUdpListener listener;
        lock (_gate)
        {
            if (!_initialized || _stop != null || _listener == null) throw new InvalidOperationException("LAN listener is not configured/active");
            listener = _listener;
        }
        await foreach (var connection in listener.AcceptAsync(cancellationToken).ConfigureAwait(false)) yield return connection;
    }
    private sealed class OwnedConnection(LanTransportPlugin owner, ITransportConnection connection) : ITransportConnection
    {
        private readonly object _closeGate = new(); private Task? _closing;
        public ConnectionId Id { get; } = connection.Id;
        public TransportProviderDescriptor Descriptor { get; } = connection.Descriptor;
        public TransportConnectionState State => connection.State;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => connection.SendAsync(payload, cancellationToken);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => connection.ReceiveAsync(cancellationToken);
        public Task CloseAsync(CancellationToken cancellationToken)
        {
            Task closing;
            lock (_closeGate) closing = _closing ??= Task.Run(async () =>
            {
                await connection.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                if (connection.State != TransportConnectionState.Closed) throw new InvalidOperationException("LAN connection did not confirm Closed");
                lock (owner._gate) owner._owned.Remove(this);
            });
            return cancellationToken.CanBeCanceled ? closing.WaitAsync(cancellationToken) : closing;
        }
    }
}
