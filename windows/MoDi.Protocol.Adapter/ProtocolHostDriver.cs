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
    ProtocolHostQrConsumption? qrConsumption = null,
    ProtocolHostPakeVerifier? pakeVerifier = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly ProtocolHostEntropy _entropy = new(io);
    private ProtocolHostReceipt? _pending;
    private bool _disposed;

    internal async Task<bool> DrainAsync(int budget, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int step = 0; step < budget; step++)
            {
                _pending ??= beforePoll?.Invoke();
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
                        14 when qrConsumption is not null && ProtocolHostQrConsumption.IsConsume(output) =>
                            await qrConsumption.CompleteAsync(output, now(), token).ConfigureAwait(false),
                        14 when pakeVerifier is not null && ProtocolHostPakeVerifier.IsSetup(output) =>
                            pakeVerifier.Complete(output, now(), token),
                        _ => await host(opcode, output, now(), token).ConfigureAwait(false)
                    };
                }

                if (_pending is not { } receipt) continue;
                int status;
                try
                {
                    if (receipt.Sensitive) token.ThrowIfCancellationRequested();
                    status = submit(receipt.Command, now());
                }
                catch when (receipt.Sensitive)
                {
                    _pending = null;
                    receipt.ClearSensitiveCommand();
                    throw;
                }
                if (status == 5) return true;
                _pending = null;
                receipt.ClearSensitiveCommand();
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
            _pending?.ClearSensitiveCommand();
            _pending = null;
        }
        finally { _reader.Release(); }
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
