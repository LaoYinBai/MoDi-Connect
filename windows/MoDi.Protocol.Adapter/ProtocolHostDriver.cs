using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MoDi.Protocol.Adapter;

internal sealed record ProtocolHostReceipt(byte[] Command, Action? Accepted = null, bool Sensitive = false)
{
    public override string ToString() => nameof(ProtocolHostReceipt);

    internal void ClearSensitiveCommand()
    {
        if (Sensitive) CryptographicOperations.ZeroMemory(Command);
    }
}

/// <summary>Drains one owner's native output. The caller owns input scheduling, lifecycle and policy.</summary>
internal sealed class ProtocolHostDriver(
    ProtocolHostIo io,
    ProtocolHostSignature signer,
    Func<byte[]?> poll,
    Func<byte[], ulong, int> submit,
    Func<ulong> now,
    Func<ushort, byte[], ulong, CancellationToken, Task<ProtocolHostReceipt?>> host,
    Func<uint, ulong, ProtocolHostIo?>? resolveUsage = null,
    Func<ProtocolHostReceipt?>? beforePoll = null,
    ProtocolHostQrPairing? qrPairing = null,
    ProtocolHostPakeVerifier? pakeVerifier = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly ProtocolHostEntropy _entropy = new(io);
    private readonly Queue<PendingReceipt> _deferred = new();
    private PendingReceipt? _pending;
    private bool _stopping;
    private bool _disposed;

    internal async Task RequestStopAsync(Action stopNative, CancellationToken token)
    {
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stopping = true;
            // Native never accepted a maintenance command that returned backpressure.
            if (_pending is { Maintenance: true }) AdvancePending();
            stopNative();
        }
        finally { _reader.Release(); }
    }

    internal async Task<bool> DrainAsync(int budget, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool skipMaintenance = false;
            for (int step = 0; step < budget; )
            {
                if (_pending is null && _deferred.Count > 0) _pending = _deferred.Dequeue();
                if (_pending is null && !_stopping && !skipMaintenance)
                {
                    if (beforePoll?.Invoke() is { } maintenance)
                    {
                        _pending = new(maintenance, null, Maintenance: true);
                    }
                }
                if (_pending is null)
                {
                    var (hasOutput, polled) = await PollNextReceiptAsync(token).ConfigureAwait(false);
                    if (!hasOutput) return false;
                    if (polled is null)
                    {
                        step++;
                        continue;
                    }
                    _pending = polled;
                }

                var pending = _pending.Value;
                var receipt = pending.Receipt;
                bool requiresActiveAttempt = receipt.Sensitive || pending.AuthorizationAttempt.HasValue;
                int status;
                try
                {
                    if (requiresActiveAttempt)
                    {
                        pending.AuthorizationAttempt?.ThrowIfCancellationRequested();
                        token.ThrowIfCancellationRequested();
                    }
                    status = submit(receipt.Command, now());
                }
                catch when (requiresActiveAttempt)
                {
                    AdvancePending();
                    throw;
                }
                if (status == 5)
                {
                    if (pending.Maintenance)
                    {
                        AdvancePending();
                        skipMaintenance = true;
                        step++;
                        continue;
                    }
                    // A pending authorization/control receipt can stall behind an unread IO/sign output.
                    bool unblocked = false;
                    while (step + 1 < budget)
                    {
                        step++;
                        var (hasOutput, next) = await PollNextReceiptAsync(token).ConfigureAwait(false);
                        if (!hasOutput) return true;
                        if (next is null) continue;
                        _deferred.Enqueue(pending);
                        _pending = next;
                        unblocked = true;
                        break;
                    }
                    if (unblocked) continue;
                    return true;
                }
                AdvancePending();
                if (status != 0) throw new IOException($"Native host receipt rejected: status {status}");
                receipt.Accepted?.Invoke();
                step++;
            }
            return true;
        }
        finally { _reader.Release(); }
    }

    private async ValueTask<(bool HasOutput, PendingReceipt? Receipt)> PollNextReceiptAsync(CancellationToken token)
    {
        var output = poll();
        if (output is null) return (false, null);
        if (output.Length < 32) throw new InvalidDataException("Truncated native output");
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2));
        var receipt = opcode switch
        {
            1 or 9 => new(await CompleteIoAsync(output, token).ConfigureAwait(false)),
            2 => new(await signer.CompleteAsync(output, now, token).ConfigureAwait(false)),
            13 => new(_entropy.Complete(output, now()), Sensitive: true),
            14 when qrPairing is not null && ProtocolHostQrPairing.IsQr(output) =>
                qrPairing.Complete(output, now()),
            14 when pakeVerifier is not null && ProtocolHostPakeVerifier.IsSetup(output) =>
                pakeVerifier.Complete(output, now(), token),
            _ => await host(opcode, output, now(), token).ConfigureAwait(false)
        };
        if (receipt is null) return (true, null);
        // Admission decision, local SAS confirmation and pairing material belong
        // to the original attempt even when another drain retries backpressure.
        CancellationToken? authorizationAttempt = opcode is 3 or 4 or 14 ? token : null;
        return (true, new PendingReceipt(receipt, authorizationAttempt, Maintenance: false));
    }

    public async ValueTask DisposeAsync()
    {
        await _reader.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            ClearAllPending();
        }
        finally { _reader.Release(); }
    }

    private void AdvancePending()
    {
        _pending?.Receipt.ClearSensitiveCommand();
        _pending = _deferred.Count > 0 ? _deferred.Dequeue() : null;
    }

    private void ClearAllPending()
    {
        _pending?.Receipt.ClearSensitiveCommand();
        _pending = null;
        while (_deferred.Count > 0)
        {
            _deferred.Dequeue().Receipt.ClearSensitiveCommand();
        }
    }

    private readonly record struct PendingReceipt(
        ProtocolHostReceipt Receipt,
        CancellationToken? AuthorizationAttempt,
        bool Maintenance);

    private Task<byte[]> CompleteIoAsync(byte[] output, CancellationToken token)
    {
        if (output.Length < 52 || !io.Owns(output.AsSpan(12, 16)))
            throw new InvalidDataException("Native I/O output belongs to another Session");
        uint alias = BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(40));
        ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(44));
        var usage = resolveUsage?.Invoke(alias, generation) ?? io;
        return usage.CompleteAsync(output, token);
    }
}
