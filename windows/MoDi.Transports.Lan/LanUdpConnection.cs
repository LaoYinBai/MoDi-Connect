using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Lan;

/// <summary>One socket, queue and I/O lifetime per connection. No P2P/shared UDP or audio dependency.</summary>
internal sealed class LanUdpConnection : ITransportConnection
{
    private readonly object _gate = new();
    private readonly Socket _socket;
    private readonly Channel<ReadOnlyMemory<byte>> _received;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Task _receive;
    private Task? _close;
    private int _state = (int)TransportConnectionState.Connected, _reader;
    public ConnectionId Id { get; } = ConnectionId.New();
    public TransportProviderDescriptor Descriptor { get; }
    public TransportConnectionState State => (TransportConnectionState)Volatile.Read(ref _state);
    internal LanUdpConnection(Socket socket, TransportProviderDescriptor descriptor, int queueCapacity)
    {
        _socket = socket; Descriptor = descriptor; _stopping = _stop.Token;
        _received = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(queueCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true, SingleReader = true });
        _receive = Task.Run(ReceiveCoreAsync);
    }
    public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > Descriptor.MaximumSendBytes) throw new ArgumentOutOfRangeException(nameof(payload));
        EnsureConnected(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        await _send.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            EnsureConnected(); var bytes = await _socket.SendAsync(payload, SocketFlags.None, linked.Token).ConfigureAwait(false);
            if (bytes != payload.Length) throw new IOException("Incomplete local datagram submission");
            EnsureConnected(); return new(bytes);
        }
        finally { _send.Release(); }
    }
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reader, 1) != 0) throw new InvalidOperationException("One data-plane reader owns a physical connection");
        try { await foreach (var packet in _received.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return packet; }
        finally { Volatile.Write(ref _reader, 0); }
    }
    private async Task ReceiveCoreAsync()
    {
        try
        {
            var buffer = new byte[Descriptor.MaximumSendBytes + 1];
            while (!_stopping.IsCancellationRequested)
            {
                var count = await _socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, _stopping).ConfigureAwait(false);
                if (count > Descriptor.MaximumSendBytes) throw new IOException("Received datagram exceeds declared LAN limit");
                // A slow reader fails only this connection, never blocks an unrelated peer or silently drops local queue data.
                if (!_received.Writer.TryWrite(buffer.AsMemory(0, count).ToArray())) throw new IOException("LAN receive queue capacity exceeded");
            }
        }
        catch (Exception error) when (!_stopping.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (State == TransportConnectionState.Connected)
                { Volatile.Write(ref _state, (int)TransportConnectionState.Failed); _received.Writer.TryComplete(error); }
            }
            _socket.Dispose();
        }
        catch (Exception) when (_stopping.IsCancellationRequested) { /* Expected owned shutdown, not a successful packet. */ }
        finally { _received.Writer.TryComplete(); }
    }
    public Task CloseAsync(CancellationToken cancellationToken)
    {
        Task closing;
        lock (_gate)
        {
            if (_close == null) { Volatile.Write(ref _state, (int)TransportConnectionState.Closing); _close = Task.Run(CloseCoreAsync); }
            closing = _close;
        }
        return cancellationToken.CanBeCanceled ? closing.WaitAsync(cancellationToken) : closing;
    }
    private async Task CloseCoreAsync()
    {
        _stop.Cancel(); _socket.Dispose(); await _receive.ConfigureAwait(false);
        await _send.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { _stop.Dispose(); Volatile.Write(ref _state, (int)TransportConnectionState.Closed); }
        finally { _send.Release(); }
    }
    private void EnsureConnected() { if (State != TransportConnectionState.Connected) throw new InvalidOperationException("LAN connection is not available"); }
}
