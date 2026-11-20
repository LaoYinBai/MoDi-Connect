using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MoDi.Protocol.Adapter;

internal sealed class ProtocolHostEntropy(ProtocolHostIo io, Action<byte[]>? fill = null)
{
    internal byte[] Complete(ReadOnlySpan<byte> output, ulong now)
    {
        if (output.Length != 52 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output[2..]) != 13 ||
            !io.Owns(output.Slice(12, 16)) || BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != 20)
            throw new InvalidDataException("Invalid native entropy request");
        ulong request = BinaryPrimitives.ReadUInt64LittleEndian(output[32..]);
        ushort purpose = BinaryPrimitives.ReadUInt16LittleEndian(output[40..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(output[42..]);
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(output[44..]);
        if (request == 0 || purpose is not (3 or 4) || count != 16 || deadline == 0)
            throw new InvalidDataException("Invalid native entropy scope");
        var body = new byte[now < deadline ? 12 + count : 12];
        BinaryPrimitives.WriteUInt64LittleEndian(body, request);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), purpose);
        try
        {
            if (body.Length > 12)
            {
                byte[] bytes = new byte[count];
                try
                {
                    if (fill is null) RandomNumberGenerator.Fill(bytes); else fill(bytes);
                    if (bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0) return io.Command(20, body.AsSpan(0, 12));
                    BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10), (ushort)count);
                    bytes.CopyTo(body, 12);
                }
                catch (CryptographicException) { return io.Command(20, body.AsSpan(0, 12)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            return io.Command(20, body);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }
}
