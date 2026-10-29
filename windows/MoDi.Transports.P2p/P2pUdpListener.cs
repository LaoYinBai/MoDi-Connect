using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.P2p;

/// <summary>Passive raw datagrams. A source tuple is not authenticated identity. Only the listener owns its socket;
/// each accepted connection owns its bounded queue and sends, never the shared receive socket.</summary>
public sealed class P2pUdpListener : ITransport, ITransportListener, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Socket _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private readonly Dictionary<IPEndPoint, PeerConnection> _active = [];
    private readonly HashSet<PeerConnection> _owned = [];
    private readonly Channel<PeerConnection> _accepted;
    private readonly int _queueCapacity, _maximumPeers;
    private readonly Task _receive;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _close;
    private int _reader;
    public int Port { get; }
    internal int OwnedConnectionCount { get { lock (_gate) return _owned.Count; } }
    public TransportProviderDescriptor Descriptor { get; }
    public P2pUdpListener(string bindAddress, int port, int maximumSendBytes = 1200, int receiveQueueCapacity = 64, int maximumPeers = 128)
    {
        if (!IPAddress.TryParse(bindAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork || port is < 0 or > 65535 ||
            maximumSendBytes is <= 0 or > 65507 || receiveQueueCapacity is <= 0 or > 256 || maximumPeers is <= 0 or > 128)
            throw new ArgumentException("Explicit IPv4 bind address/port and bounded listener budgets required");
        Descriptor = new(TransportProviderId.Parse("transport.p2p"), TransportDeliveryMode.Message, maximumSendBytes);
        _queueCapacity = receiveQueueCapacity; _maximumPeers = maximumPeers; _stopping = _stop.Token;
        _accepted = Channel.CreateBounded<PeerConnection>(new BoundedChannelOptions(maximumPeers) { SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false });
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { _socket.Bind(new IPEndPoint(address, port)); Port = ((IPEndPoint)_socket.LocalEndPoint!).Port; }
        catch { _socket.Dispose(); _stop.Dispose(); throw; }
        _receive = Task.Run(ReceiveCoreAsync);
        _started.SetResult();
    }
    public async IAsyncEnumerable<ITransportConnection> AcceptAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reader, 1) != 0) throw new InvalidOperationException("One host owns listener admission");
        try
        {
            await foreach (var child in _accepted.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                if (child.State == TransportConnectionState.Connected) yield return child;
                else await child.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _reader, 0); }
    }
    private async Task ReceiveCoreAsync()
    {
        try
        {
            await _started.Task.ConfigureAwait(false);
            // Receive the full IPv4 datagram so an oversized packet can be attributed to its own source.
            var buffer = new byte[65535];
            while (!_stopping.IsCancellationRequested)
            {
                var packet = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stopping).ConfigureAwait(false);
                var endpoint = (IPEndPoint)packet.RemoteEndPoint; PeerConnection? child;
                lock (_gate)
                {
                    if (_close != null) break;
                    _active.TryGetValue(endpoint, out child);
                    if (child == null && packet.ReceivedBytes <= Descriptor.MaximumSendBytes && _owned.Count < _maximumPeers)
                    {
                        child = new PeerConnection(this, endpoint); _active.Add(endpoint, child); _owned.Add(child);
                        if (!_accepted.Writer.TryWrite(child)) { _active.Remove(endpoint); _owned.Remove(child); child.RejectUnpublished(); child = null; }
                    }
                }
                child?.Push(buffer.AsSpan(0, packet.ReceivedBytes));
            }
        }
        catch (Exception error) when (!_stopping.IsCancellationRequested)
        {
            PeerConnection[] children; lock (_gate) children = _owned.ToArray();
            foreach (var child in children) child.Fail(error);
            _accepted.Writer.TryComplete(error);
            _ = Close().ContinueWith(task => { _ = task.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception) when (_stopping.IsCancellationRequested) { }
        finally { _accepted.Writer.TryComplete(); }
    }
    private void ForgetActive(PeerConnection child)
    { lock (_gate) if (_active.TryGetValue(child.Endpoint, out var current) && ReferenceEquals(current, child)) _active.Remove(child.Endpoint); }
    private Task Close()
    {
        lock (_gate)
        {
            if (_close != null) return _close;
            var children = _owned.ToArray();
            return _close = Task.Run(async () =>
            {
                var operations = children.Select(child => child.CloseAsync(CancellationToken.None)).ToArray();
                _stop.Cancel(); _socket.Dispose(); await _receive.ConfigureAwait(false);
                var failures = new List<Exception>();
                foreach (var operation in operations) try { await operation.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                _stop.Dispose();
                if (failures.Count > 0) throw new AggregateException("P2P listener child cleanup did not converge", failures);
            });
        }
    }
    public ValueTask DisposeAsync() => new(Close());

    private sealed class PeerConnection : ITransportConnection
    {
        private readonly P2pUdpListener _listener;
        internal IPEndPoint Endpoint { get; }
        private readonly Channel<ReadOnlyMemory<byte>> _received;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationToken _stopping;
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly object _closeGate = new();
        private int _state = (int)TransportConnectionState.Connected, _reader;
        private Task? _close;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor => _listener.Descriptor;
        public TransportConnectionState State => (TransportConnectionState)Volatile.Read(ref _state);
        internal PeerConnection(P2pUdpListener listener, IPEndPoint endpoint)
        {
            _listener = listener; Endpoint = endpoint; _stopping = _stop.Token;
            _received = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(listener._queueCapacity) { SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false });
        }
        internal void RejectUnpublished() { Volatile.Write(ref _state, (int)TransportConnectionState.Closed); _received.Writer.TryComplete(); _stop.Dispose(); }
        internal void Push(ReadOnlySpan<byte> bytes)
        {
            if (State != TransportConnectionState.Connected) return;
            if (bytes.Length > Descriptor.MaximumSendBytes) { Fail(new IOException("Source datagram exceeds P2P limit")); return; }
            if (!_received.Writer.TryWrite(bytes.ToArray()) && State == TransportConnectionState.Connected) Fail(new IOException("Source receive queue capacity exceeded"));
        }
        internal void Fail(Exception error)
        {
            if (Interlocked.CompareExchange(ref _state, (int)TransportConnectionState.Failed, (int)TransportConnectionState.Connected) != (int)TransportConnectionState.Connected) return;
            _received.Writer.TryComplete(error); _listener.ForgetActive(this);
        }
        public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            if (payload.Length > Descriptor.MaximumSendBytes) throw new ArgumentOutOfRangeException(nameof(payload)); EnsureConnected();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping, _listener._stopping);
            await _send.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                EnsureConnected(); var count = await _listener._socket.SendToAsync(payload, SocketFlags.None, Endpoint, linked.Token).ConfigureAwait(false);
                if (count != payload.Length) throw new IOException("Incomplete local datagram submission"); EnsureConnected(); return new(count);
            }
            finally { _send.Release(); }
        }
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _reader, 1) != 0) throw new InvalidOperationException("One reader owns a source connection");
            try { await foreach (var packet in _received.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return packet; }
            finally { Volatile.Write(ref _reader, 0); }
        }
        public Task CloseAsync(CancellationToken cancellationToken)
        {
            Task closing;
            lock (_closeGate)
            {
                if (_close == null)
                {
                    Volatile.Write(ref _state, (int)TransportConnectionState.Closing); _received.Writer.TryComplete(); _listener.ForgetActive(this);
                    _close = Task.Run(async () =>
                    {
                        _stop.Cancel(); await _send.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try { _stop.Dispose(); Volatile.Write(ref _state, (int)TransportConnectionState.Closed); lock (_listener._gate) _listener._owned.Remove(this); }
                        finally { _send.Release(); }
                    });
                }
                closing = _close;
            }
            return cancellationToken.CanBeCanceled ? closing.WaitAsync(cancellationToken) : closing;
        }
        private void EnsureConnected() { if (State != TransportConnectionState.Connected || _listener._stopping.IsCancellationRequested) throw new InvalidOperationException("P2P source connection unavailable"); }
    }
}
