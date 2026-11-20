using System.Buffers.Binary;

namespace MoDi.Protocol.Adapter;

internal sealed record ProtocolHostReceipt(byte[] Command, Action? Accepted = null);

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
    ProtocolHostQrConsumption? qrConsumption = null)
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private readonly ProtocolHostEntropy _entropy = new(io);
    private ProtocolHostReceipt? _pending;

    internal async Task<bool> DrainAsync(int budget, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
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
                        13 => new(_entropy.Complete(output, now())),
                        14 when qrConsumption is not null && ProtocolHostQrConsumption.IsConsume(output) =>
                            await qrConsumption.CompleteAsync(output, now(), token).ConfigureAwait(false),
                        _ => await host(opcode, output, now(), token).ConfigureAwait(false)
                    };
                }

                if (_pending is not { } receipt) continue;
                int status = submit(receipt.Command, now());
                if (status == 5) return true;
                _pending = null;
                if (status != 0) throw new IOException($"Native host receipt rejected: status {status}");
                receipt.Accepted?.Invoke();
            }
            return true;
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
