
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Bluetooth;

/// <summary>Owns only this RFCOMM stream. Bounded byte chunks preserve order, never invent message framing.</summary>
internal sealed class BluetoothStreamConnection : ITransportConnection
{
    private readonly object _gate = new();
    private readonly IDisposable _handle;
    private readonly Stream _stream;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Channel<ReadOnlyMemory<byte>> _received = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _receive;
    private Task? _closing;
    private int _state = (int)TransportConnectionState.Connected, _reader, _eof;
    public ConnectionId Id { get; } = ConnectionId.New();
    public TransportProviderDescriptor Descriptor { get; }
    public TransportConnectionState State => (TransportConnectionState)Volatile.Read(ref _state);
    internal BluetoothStreamConnection(Stream stream, IDisposable handle, TransportProviderDescriptor descriptor)
    { _handle = handle; _stream = stream; Descriptor = descriptor; _stopping = _stop.Token; _receive = Task.Run(ReadCoreAsync); _started.SetResult(); }
    public async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > Descriptor.MaximumSendBytes) throw new ArgumentOutOfRangeException(nameof(payload));
        EnsureConnected(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        await _send.WaitAsync(linked.Token).ConfigureAwait(false);
        try { EnsureConnected(); await _stream.WriteAsync(payload, linked.Token).ConfigureAwait(false); EnsureConnected(); return new(payload.Length); }
        catch
        {
            // WriteAsync failure/cancellation may have transferred a prefix. No further writes may reuse this stream.
            // Cleanup is retained and joined by CloseAsync/the owner, after this send releases its semaphore.
            _ = CloseAsync(CancellationToken.None);
            throw;
        }
        finally { _send.Release(); }
    }
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reader, 1) != 0) throw new InvalidOperationException("One reader owns this physical Bluetooth stream");
        try { await foreach (var chunk in _received.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return chunk; }
        finally { Volatile.Write(ref _reader, 0); }
        if (Volatile.Read(ref _eof) != 0) await CloseAsync(CancellationToken.None).ConfigureAwait(false);
    }
    private async Task ReadCoreAsync()
    {
        await _started.Task.ConfigureAwait(false);
        try
        {
            var buffer = new byte[16384];
            while (!_stopping.IsCancellationRequested)
            {
                var count = await _stream.ReadAsync(buffer, _stopping).ConfigureAwait(false);
                if (count == 0) { Volatile.Write(ref _eof, 1); break; }
                // TCP backpressure belongs to this stream. A slow consumer cannot block an unrelated connection.
                await _received.Writer.WriteAsync(buffer.AsMemory(0, count).ToArray(), _stopping).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (!_stopping.IsCancellationRequested)
        {
            lock (_gate) if (State == TransportConnectionState.Connected) { Volatile.Write(ref _state, (int)TransportConnectionState.Failed); _received.Writer.TryComplete(error); }
            _handle.Dispose(); _stream.Dispose();
        }
        catch (Exception) when (_stopping.IsCancellationRequested) { }
        finally { _received.Writer.TryComplete(); if (Volatile.Read(ref _eof) != 0) _ = CloseAsync(CancellationToken.None); }
    }
    public Task CloseAsync(CancellationToken cancellationToken)
    {
        Task operation;
        lock (_gate)
        {
            if (_closing == null)
            {
                Volatile.Write(ref _state, (int)TransportConnectionState.Closing);
                _closing = Task.Run(async () =>
                {
                    _stop.Cancel(); _handle.Dispose(); _stream.Dispose(); await _receive.ConfigureAwait(false);
                    await _send.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try { _stop.Dispose(); Volatile.Write(ref _state, (int)TransportConnectionState.Closed); }
                    finally { _send.Release(); }
                });
            }
            operation = _closing;
        }
        return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation;
    }
    private void EnsureConnected() { if (State != TransportConnectionState.Connected) throw new InvalidOperationException("Bluetooth stream unavailable"); }
}
