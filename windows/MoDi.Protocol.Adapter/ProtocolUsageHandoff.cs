using MoDi.App.Contracts.Transports;

namespace MoDi.Protocol.Adapter;

/// <summary>Retains the native Path while its host write and cleanup owner changes once.</summary>
internal sealed class ProtocolUsageHandoff(
    Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> provisional)
{
    private readonly object _gate = new();
    private Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> _send = provisional;
    private Func<CancellationToken, Task>? _release;
    private Task? _releasing;
    private bool _transferring, _released;
    private int _inflight;
    private TaskCompletionSource? _drained;

    internal async Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> send;
        lock (_gate)
        {
            if (_transferring || _released) throw new InvalidOperationException("Protocol usage is not writable");
            if (_inflight++ == 0) _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            send = _send;
        }
        try { return await send(data, token).ConfigureAwait(false); }
        finally
        {
            lock (_gate) if (--_inflight == 0) _drained!.TrySetResult();
        }
    }

    internal async Task TransferAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>> send,
        Func<CancellationToken, Task> release, CancellationToken token)
    {
        Task drain;
        lock (_gate)
        {
            if (_released || _transferring || _release is not null)
                throw new InvalidOperationException("Protocol usage cannot be transferred");
            _transferring = true;
            drain = _drained?.Task ?? Task.CompletedTask;
        }
        try
        {
            await drain.WaitAsync(token).ConfigureAwait(false);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_released) throw new InvalidOperationException("Protocol usage already closed");
                _send = send;
                _release = release;
            }
        }
        finally { lock (_gate) _transferring = false; }
    }

    internal Task ReleaseAsync()
    {
        lock (_gate)
        {
            _released = true;
            if (_releasing is { IsFaulted: true } or { IsCanceled: true })
                _releasing = null;
            var drain = _drained?.Task ?? Task.CompletedTask;
            var release = _release;
            return _releasing ??= Task.Run(async () =>
            {
                await drain.ConfigureAwait(false);
                if (release is not null) await release(CancellationToken.None).ConfigureAwait(false);
            });
        }
    }
}
