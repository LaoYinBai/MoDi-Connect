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
    private ProtocolHostReceipt? _pending;
    private CancellationToken? _authorizationAttempt;
    private bool _pendingMaintenance, _stopping;
    private bool _disposed;

    internal async Task RequestStopAsync(Action stopNative, CancellationToken token)
    {
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _stopping = true;
            // Native never accepted a maintenance command that returned backpressure.
            if (_pendingMaintenance) ClearPending();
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
            for (int step = 0; step < budget; step++)
            {
                if (_pending is null && !_stopping && !skipMaintenance)
                {
                    _pending = beforePoll?.Invoke();
                    _pendingMaintenance = _pending is not null;
                }
                if (_pending is null)
                {
                    var output = poll();
                    if (output is null) return false;
                    if (output.Length < 32) throw new InvalidDataException("Truncated native output");
                    ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2));
                    _pending = opcode switch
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
                    // Admission decision, local SAS confirmation and pairing material belong
                    // to the original attempt even when another drain retries backpressure.
                    if (_pending is not null && opcode is 3 or 4 or 14) _authorizationAttempt = token;
                }

                if (_pending is not { } receipt) continue;
                bool requiresActiveAttempt = receipt.Sensitive || _authorizationAttempt.HasValue;
                int status;
                try
                {
                    if (requiresActiveAttempt)
                    {
                        _authorizationAttempt?.ThrowIfCancellationRequested();
                        token.ThrowIfCancellationRequested();
                    }
                    status = submit(receipt.Command, now());
                }
                catch when (requiresActiveAttempt)
                {
                    ClearPending();
                    throw;
                }
                if (status == 5)
                {
                    if (_pendingMaintenance)
                    {
                        ClearPending();
                        skipMaintenance = true;
                        continue;
                    }
                    return true;
                }
                ClearPending();
                if (status != 0) throw new IOException($"Native host receipt rejected: status {status}");
                receipt.Accepted?.Invoke();
            }
            return true;
        }
        finally { _reader.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _reader.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            ClearPending();
        }
        finally { _reader.Release(); }
    }

    private void ClearPending()
    {
        _pending?.ClearSensitiveCommand();
        _pending = null;
        _pendingMaintenance = false;
        _authorizationAttempt = null;
    }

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
