using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Bluetooth;

/// <summary>Passive restart-only listener. No outbound connect, handshake, audio or other transport dependency.</summary>
public sealed class BluetoothTransportPlugin(Func<IBluetoothAcceptServer> createServer) : IPlugin, ITransport, ITransportListener
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<ITransportConnection> _accepted = Channel.CreateBounded<ITransportConnection>(128);
    private readonly HashSet<ITransportConnection> _owned = [];
    private IBluetoothAcceptServer? _server;
    private Task? _loop, _stopping;
    private int _reader;
    private bool _initialized;
    private Exception? _lateCleanupFailure;
    public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("transport.bluetooth"), TransportDeliveryMode.ByteStream, 65536);
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("builtin.transport.bluetooth"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.5",
        Deployment = PluginDeployment.SingleEnd, Roles = [PluginRole.Transport], ProvidedCapabilities = [CapabilityId.Parse("transport.bluetooth")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_initialized || _stopping != null) throw new InvalidOperationException("Bluetooth provider cannot be reinitialized");
            context.Resources.Defer(() => new ValueTask(Stop())); _initialized = true;
        }
        return Task.CompletedTask;
    }
    public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reader, 1) != 0) throw new InvalidOperationException("One host owns Bluetooth admission");
        try
        {
            lock (_gate)
            {
                if (!_initialized || _stopping != null) throw new InvalidOperationException("Bluetooth provider unavailable");
                _loop ??= Task.Run(AcceptCoreAsync);
            }
            await foreach (var child in _accepted.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                if (child.State == TransportConnectionState.Connected) yield return child;
        }
        finally { Volatile.Write(ref _reader, 0); }
    }
    private async Task AcceptCoreAsync()
    {
        try
        {
            // Native server creation may involve blocking platform APIs; this owned loop already runs off UI/kernel locks.
            var server = createServer(); bool rejected;
            lock (_gate) { _server = server; rejected = _stopping != null; }
            if (rejected)
            {
                try { server.Stop(); } catch (Exception error) { lock (_gate) _lateCleanupFailure = error; }
                return;
            } // Stop owns a late result even if the factory ignored cancellation.
            while (!_lifetime.IsCancellationRequested)
            {
                var accepted = await _server!.AcceptAsync().ConfigureAwait(false);
                ITransportConnection? child = null;
                try
                {
                    lock (_gate)
                    {
                        if (_stopping == null && _owned.Count < 128)
                        {
                            child = new OwnedConnection(this, new BluetoothStreamConnection(accepted.Stream, accepted.Handle, Descriptor));
                            _owned.Add(child);
                        }
                    }
                }
                finally { if (child == null) { accepted.Handle.Dispose(); accepted.Stream.Dispose(); } }
                if (child != null) await _accepted.Writer.WriteAsync(child, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            lock (_gate) if (_stopping == null) { _accepted.Writer.TryComplete(error); _ = Stop(); }
        }
        finally { _accepted.Writer.TryComplete(); }
    }
    public Task ReleaseAsync(CancellationToken cancellationToken) => Stop().WaitAsync(cancellationToken);
    private Task Stop()
    {
        lock (_gate) return _stopping ??= Task.Run(async () =>
        {
            var errors = new List<Exception>();
            try { _server?.Stop(); } catch (Exception error) { errors.Add(error); }
            _lifetime.Cancel();
            Task? accepting; ITransportConnection[] children;
            lock (_gate) { accepting = _loop; children = _owned.ToArray(); }
            var closes = children.Select(child => child.CloseAsync(default)).ToArray();
            if (accepting != null) await accepting.ConfigureAwait(false);
            lock (_gate) if (_lateCleanupFailure != null) errors.Add(_lateCleanupFailure);
            foreach (var close in closes) try { await close.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
            _accepted.Writer.TryComplete();
            if (errors.Count != 0) throw new AggregateException("Bluetooth resource cleanup did not converge", errors);
            _lifetime.Dispose();
        });
    }
    private sealed class OwnedConnection(BluetoothTransportPlugin owner, ITransportConnection inner) : ITransportConnection
    {
        private readonly object _gate = new(); private Task? _closing;
        public ConnectionId Id => inner.Id;
        public TransportProviderDescriptor Descriptor => inner.Descriptor;
        public TransportConnectionState State => inner.State;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => inner.SendAsync(payload, cancellationToken);
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => inner.ReceiveAsync(cancellationToken);
        public Task CloseAsync(CancellationToken cancellationToken)
        {
            Task operation;
            lock (_gate) operation = _closing ??= Task.Run(async () =>
            {
                await inner.CloseAsync(default).ConfigureAwait(false);
                if (inner.State != TransportConnectionState.Closed) throw new IOException("Bluetooth stream did not close");
                lock (owner._gate) owner._owned.Remove(this);
            });
            return operation.WaitAsync(cancellationToken);
        }
    }
}
