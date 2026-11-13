using System.Buffers.Binary;

namespace MoDi.Protocol.Adapter;

/// <summary>Drains one owner's native output. The caller owns input scheduling, lifecycle and policy.</summary>
internal sealed class ProtocolHostDriver(
    ProtocolHostIo io,
    ProtocolHostSignature signer,
    Func<byte[]?> poll,
    Func<byte[], ulong, int> submit,
    Func<ulong> now,
    Func<ushort, byte[], ulong, CancellationToken, Task<byte[]?>> host)
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private byte[]? _pending;

    internal async Task<bool> DrainAsync(int budget, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        await _reader.WaitAsync(token).ConfigureAwait(false);
        try
        {
            for (int step = 0; step < budget; step++)
            {
                if (_pending is null)
                {
                    var output = poll();
                    if (output is null) return false;
                    if (output.Length < 32) throw new InvalidDataException("Truncated native output");
                    ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2));
                    _pending = opcode switch
                    {
                        1 or 9 => await io.CompleteAsync(output, token).ConfigureAwait(false),
                        2 => await signer.CompleteAsync(output, now, token).ConfigureAwait(false),
                        _ => await host(opcode, output, now(), token).ConfigureAwait(false)
                    };
                }

                if (_pending is null) continue;
                int status = submit(_pending, now());
                if (status == 5) return true;
                if (status != 0) throw new IOException($"Native host receipt rejected: status {status}");
                _pending = null;
            }
            return true;
        }
        finally { _reader.Release(); }
    }
}
