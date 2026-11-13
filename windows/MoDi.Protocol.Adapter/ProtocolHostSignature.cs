using System.Buffers.Binary;

namespace MoDi.Protocol.Adapter;

/// <summary>Only the key selected for this local identity can sign an owned native request.</summary>
internal sealed class ProtocolHostSignature
{
    private readonly ProtocolHostIo _io;
    private readonly byte[] _instance;
    private readonly byte[] _key;
    private readonly Func<ReadOnlyMemory<byte>, CancellationToken, Task<byte[]>> _sign;

    internal ProtocolHostSignature(ProtocolHostIo io, ReadOnlySpan<byte> instance, ReadOnlySpan<byte> key,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<byte[]>> sign)
    {
        if (instance.Length != 16 || key.Length is 0 or > 128) throw new ArgumentException("Invalid local signer scope");
        _io = io;
        _instance = instance.ToArray();
        _key = key.ToArray();
        _sign = sign;
    }

    internal async Task<byte[]> CompleteAsync(byte[] output, Func<ulong> now, CancellationToken token)
    {
        var (operation, purpose, key, deadline, payload) = ReadRequest(output);
        byte outcome;
        byte[] signature = [];
        if (purpose != 1 || !key.AsSpan().SequenceEqual(_key))
            outcome = 1;
        else if (token.IsCancellationRequested || now() >= deadline)
            outcome = 3;
        else
        {
            try
            {
                var result = await _sign(payload, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || now() >= deadline)
                    outcome = 3;
                else if (result.Length != 64)
                    outcome = 4;
                else
                {
                    outcome = 0;
                    signature = result;
                }
            }
            catch (OperationCanceledException) { outcome = 3; }
            catch { outcome = 4; }
        }
        var body = new byte[13 + key.Length + signature.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(body, operation);
        body[8] = outcome;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(9), (ushort)key.Length);
        key.CopyTo(body, 11);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(11 + key.Length), (ushort)signature.Length);
        signature.CopyTo(body, 13 + key.Length);
        return _io.Command(8, body);
    }

    private (ulong Operation, ushort Purpose, byte[] Key, ulong Deadline, ReadOnlyMemory<byte> Payload)
        ReadRequest(byte[] output)
    {
        if (output.Length < 55 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2)) != 2 ||
            !output.AsSpan(12, 16).SequenceEqual(_instance) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(28)) != output.Length - 32)
            throw new InvalidDataException("Invalid native signing request");
        ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(32));
        ushort purpose = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(40));
        int keyBytes = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(42));
        if (operation == 0 || keyBytes is 0 or > 128 || output.Length < 54 + keyBytes)
            throw new InvalidDataException("Invalid native signing scope");
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(44 + keyBytes));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(52 + keyBytes));
        if (count is 0 or > 4096 || count != output.Length - 54 - keyBytes)
            throw new InvalidDataException("Invalid native signing bytes");
        return (operation, purpose, output.AsSpan(44, keyBytes).ToArray(), deadline,
            output.AsMemory(54 + keyBytes));
    }
}
