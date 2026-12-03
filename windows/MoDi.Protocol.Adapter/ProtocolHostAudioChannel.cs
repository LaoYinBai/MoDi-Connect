using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Channels;

namespace MoDi.Protocol.Adapter;

internal sealed class ProtocolHostAudioChannel(ProtocolHostIo io, string provider, bool incoming)
{
    internal const int MaximumMessage = 4096;
    private const ulong ReceiveCredit = 8 * MaximumMessage;
    private const string Purpose = "audio.primary";
    private readonly byte _receiveDirection = incoming ? (byte)0 : (byte)1;
    private readonly byte _receiveMask = incoming ? (byte)1 : (byte)2;
    private readonly byte[] _provider = Encoding.UTF8.GetBytes(provider);

    internal sealed record Proposal(ulong Request, uint Alias, byte[] OpenId, bool MatchesAudio);

    internal Proposal ReadProposal(byte[] output)
    {
        var body = ReadOutput(5, output);
        using var stream = new MemoryStream(body.ToArray(), writable: false);
        using var reader = new BinaryReader(stream);
        ulong request = reader.ReadUInt64();
        uint alias = reader.ReadUInt32();
        int length = reader.ReadUInt16();
        if (request == 0 || alias == 0 || length != stream.Length - stream.Position ||
            reader.ReadUInt64() == 0 || reader.ReadUInt32() != alias)
            throw new InvalidDataException("Invalid incoming Channel correlation");

        byte[] open = reader.ReadBytes(16);
        if (open.Length != 16 || open.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid incoming Channel identifier");
        if (reader.ReadBytes(16).Length != 16) throw new EndOfStreamException();
        string service = ReadIdentifier(reader);
        string version = ReadIdentifier(reader);
        string purpose = ReadIdentifier(reader);
        byte directions = reader.ReadByte();
        byte delivery = reader.ReadByte();
        uint maximum = reader.ReadUInt32();
        uint ttl = reader.ReadUInt32();
        ulong initialCredit = reader.ReadUInt64();
        int providers = reader.ReadByte();
        bool matchesProvider = false;
        for (int i = 0; i < providers; i++)
            matchesProvider |= ReadIdentifier(reader) == provider;
        int properties = reader.ReadUInt16();
        if (properties != stream.Length - stream.Position)
            throw new InvalidDataException("Invalid incoming Channel properties");

        return new(request, alias, open,
            service == ProtocolHostCapabilities.AudioService && version == ProtocolHostCapabilities.AudioVersion &&
            purpose == Purpose && directions == _receiveMask && delivery == 1 && maximum == MaximumMessage &&
            ttl == 0 && initialCredit == 0 && matchesProvider && properties == 0);
    }

    internal byte[] Decide(Proposal proposal, Guid? business)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(proposal.Request);
        writer.Write(proposal.Alias);
        writer.Write(proposal.OpenId);
        if (business is { } id)
        {
            if (!proposal.MatchesAudio || id == Guid.Empty) throw new InvalidOperationException("Invalid audio Channel owner");
            writer.Write(id.ToByteArray(bigEndian: true));
            writer.Write((byte)1);
            writer.Write(Guid.NewGuid().ToByteArray(bigEndian: true));
            writer.Write(1UL);
            writer.Write(_receiveMask);
            writer.Write((byte)1);
            writer.Write(checked((ushort)_provider.Length));
            writer.Write(_provider);
            writer.Write(_receiveDirection == 0 ? ReceiveCredit : 0UL);
            writer.Write(_receiveDirection == 1 ? ReceiveCredit : 0UL);
            writer.Write((ushort)0);
        }
        else
        {
            writer.Write(new byte[59]);
            writer.Write((ushort)6);
        }
        return io.Command(5, stream.ToArray());
    }

    internal byte[] Close(uint alias, Guid business)
    {
        Span<byte> body = stackalloc byte[24];
        WriteOwner(body, alias, business);
        body[20..].Clear();
        body[20] = 2;
        return io.Command(6, body);
    }

    internal byte[] UpdateProperties(uint alias, Guid business, ChannelProperties properties)
    {
        byte[] snapshot = ProtocolHostChannelProperties.Encode(properties);
        byte[] body = new byte[22 + snapshot.Length];
        WriteOwner(body, alias, business);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(20), checked((ushort)snapshot.Length));
        snapshot.CopyTo(body, 22);
        return io.Command(17, body);
    }

    internal (uint Alias, byte Phase, ushort Reason) ReadPhase(byte[] output)
    {
        var body = ReadOutput(8, output);
        if (body.Length != 7) throw new InvalidDataException("Invalid Channel phase");
        return (BinaryPrimitives.ReadUInt32LittleEndian(body), body[4], BinaryPrimitives.ReadUInt16LittleEndian(body[5..]));
    }

    internal (uint Alias, ulong Revision, ChannelProperties Snapshot) ReadProperties(byte[] output)
    {
        var body = ReadOutput(11, output);
        if (body.Length < 15 || body[4] != _receiveDirection ||
            BinaryPrimitives.ReadUInt16LittleEndian(body[13..]) != body.Length - 15)
            throw new InvalidDataException("Invalid native Channel properties");
        return (BinaryPrimitives.ReadUInt32LittleEndian(body),
            BinaryPrimitives.ReadUInt64LittleEndian(body[5..]), ProtocolHostChannelProperties.Decode(body[15..]));
    }

    internal ProtocolHostMessage MessageOwner(byte[] output, uint alias, Guid business) =>
        new(io, output.AsSpan(12, 16), alias, business.ToByteArray(bigEndian: true), _receiveDirection, MaximumMessage);

    internal ReadOnlySpan<byte> ReadOutput(ushort opcode, byte[] output)
    {
        if (output.Length < 32 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(2)) != opcode ||
            !io.Owns(output.AsSpan(12, 16)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(28)) != output.Length - 32)
            throw new InvalidDataException("Invalid native Channel output");
        return output.AsSpan(32);
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static string ReadIdentifier(BinaryReader reader)
    {
        int length = reader.ReadUInt16();
        if (length is < 1 or > 128) throw new InvalidDataException("Invalid Channel identifier size");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Utf8.GetString(bytes);
    }

    private static void WriteOwner(Span<byte> body, uint alias, Guid business)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(body, alias);
        business.TryWriteBytes(body.Slice(4, 16), bigEndian: true, out _);
    }
}
