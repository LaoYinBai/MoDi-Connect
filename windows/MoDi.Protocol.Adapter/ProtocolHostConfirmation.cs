using System.Buffers.Binary;
using MoDi.App.Contracts.Connectivity;

namespace MoDi.Protocol.Adapter;

/// <summary>Local consent input to an exact native request. The native owner verifies the protected peer response.</summary>
internal sealed class ProtocolHostConfirmation(ProtocolHostIo io)
{
    internal sealed record Request(ProtocolHostConfirmation Owner, ulong Operation, ulong DeadlineUs,
        (int First, int Second, int Third) Digits, PeerId Peer);

    internal Request Read(ReadOnlySpan<byte> output)
    {
        if (output.Length != 86 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output[2..]) != 4 || !io.Owns(output.Slice(12, 16)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != 54)
            throw new InvalidDataException("Invalid native confirmation request");
        ulong op = BinaryPrimitives.ReadUInt64LittleEndian(output[32..]);
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(output[40..]);
        int first = BinaryPrimitives.ReadUInt16LittleEndian(output[48..]);
        int second = BinaryPrimitives.ReadUInt16LittleEndian(output[50..]);
        int third = BinaryPrimitives.ReadUInt16LittleEndian(output[52..]);
        var peer = output[54..];
        if (op == 0 || deadline == 0 || first is < 1000 or > 9191 ||
            second is < 1000 or > 9191 || third is < 1000 or > 9191 ||
            peer.IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid native confirmation scope");
        return new(this, op, deadline, (first, second, third), PeerId.Parse(Convert.ToHexStringLower(peer)));
    }

    internal byte[] Respond(Request request, bool accepted, ulong now)
    {
        if (!ReferenceEquals(request.Owner, this)) throw new ArgumentException("Foreign native confirmation");
        Span<byte> body = stackalloc byte[9];
        BinaryPrimitives.WriteUInt64LittleEndian(body, request.Operation);
        body[8] = accepted && now < request.DeadlineUs ? (byte)1 : (byte)0;
        return io.Command(10, body);
    }
}
