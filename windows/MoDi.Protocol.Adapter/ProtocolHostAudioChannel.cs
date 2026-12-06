using System.Buffers.Binary;
using System.Text;
using MoDi.App.Contracts.Channels;

namespace MoDi.Protocol.Adapter;

internal sealed class ProtocolHostAudioChannel(ProtocolHostIo io, string provider, bool incoming)
{
    internal const int MaximumMessage = 4096;
    internal const ulong ReceiveCredit = 8 * MaximumMessage;
    private readonly byte _sendDirection = incoming ? (byte)1 : (byte)0;
    private readonly byte _receiveDirection = incoming ? (byte)0 : (byte)1;
    private readonly byte _sendMask = incoming ? (byte)2 : (byte)1;
    private readonly byte _receiveMask = incoming ? (byte)1 : (byte)2;
    private readonly byte[] _provider = Encoding.UTF8.GetBytes(provider);

    internal byte SendMask => _sendMask;
    internal byte ReceiveMask => _receiveMask;

    internal sealed record Proposal(
        ulong Request,
        uint Alias,
        byte[] OpenId,
        string Service,
        string Version,
        string Purpose,
        byte Directions,
        ulong InitialCredit,
        IReadOnlyList<string> ProposedProviders,
        bool Valid);

    internal byte[] Open(Guid business, string service, string version, string purpose, byte directions,
        IReadOnlyList<string>? providers = null)
    {
        if (business == Guid.Empty || directions is 0 or > 3)
            throw new ArgumentException("Invalid outgoing Channel parameters");
        byte[] serviceBytes = EncodeIdentifier(service);
        byte[] versionBytes = EncodeIdentifier(version);
        byte[] purposeBytes = EncodeIdentifier(purpose);
        var encodedProviders = EncodeProviders(providers ?? [provider]);
        ulong receiveCredit = (directions & _receiveMask) != 0 ? ReceiveCredit : 0UL;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(business.ToByteArray(bigEndian: true));
        WriteField(writer, serviceBytes);
        WriteField(writer, versionBytes);
        WriteField(writer, purposeBytes);
        writer.Write(directions);
        writer.Write((byte)1); // ReliableOrdered
        writer.Write((uint)MaximumMessage);
        writer.Write(0u);
        writer.Write(receiveCredit);
        writer.Write((byte)encodedProviders.Count);
        foreach (byte[] item in encodedProviders) WriteField(writer, item);
        writer.Write(Guid.NewGuid().ToByteArray(bigEndian: true));
        writer.Write(1UL);
        writer.Write((ushort)0);
        return io.Command(12, stream.ToArray());
    }

    internal byte[] Send(uint alias, Guid business, ReadOnlySpan<byte> payload)
    {
        if (alias == 0 || business == Guid.Empty)
            throw new ArgumentException("Invalid Channel owner for Send");
        if (payload.Length > MaximumMessage)
            throw new ArgumentException("Message exceeds native Channel limit", nameof(payload));
        byte[] body = new byte[28 + payload.Length];
        WriteOwner(body, alias, business);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24), checked((uint)payload.Length));
        payload.CopyTo(body.AsSpan(28));
        return io.Command(4, body);
    }

    internal Proposal ReadProposal(byte[] output, Func<string, bool>? isProviderAllowed = null)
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
        var proposed = new List<string>(providers);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool uniqueProviders = providers is >= 1 and <= 16;
        for (int i = 0; i < providers; i++)
        {
            string entry = ReadIdentifier(reader);
            proposed.Add(entry);
            if (!seen.Add(entry)) uniqueProviders = false;
        }
        var allow = isProviderAllowed ?? (entry => entry == provider);
        bool matchesProvider = uniqueProviders && proposed.Any(allow);
        int properties = reader.ReadUInt16();
        if (properties != stream.Length - stream.Position)
            throw new InvalidDataException("Invalid incoming Channel properties");

        bool validCredit = (directions & _sendMask) != 0 ? initialCredit <= ReceiveCredit : initialCredit == 0;
        bool valid = directions is >= 1 and <= 3 && delivery == 1 && maximum == MaximumMessage &&
            ttl == 0 && validCredit && matchesProvider && properties == 0;
        return new(request, alias, open, service, version, purpose, directions, initialCredit,
            Array.AsReadOnly(proposed.ToArray()), valid);
    }

    internal byte[] Decide(Proposal proposal, Guid? business, byte acceptedDirections = 0,
        IReadOnlyList<string>? acceptedProviders = null)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(proposal.Request);
        writer.Write(proposal.Alias);
        writer.Write(proposal.OpenId);
        if (business is { } id)
        {
            if (!proposal.Valid || id == Guid.Empty || acceptedDirections is 0 or > 3 ||
                (proposal.Directions & acceptedDirections) != acceptedDirections)
                throw new InvalidOperationException("Invalid Channel decision owner or directions");
            IReadOnlyList<string> selected = acceptedProviders ??
                (proposal.ProposedProviders.Contains(provider, StringComparer.Ordinal) ? [provider] : []);
            var encodedProviders = EncodeProviders(selected);
            if (selected.Any(item => !proposal.ProposedProviders.Contains(item, StringComparer.Ordinal)))
                throw new InvalidOperationException("Accepted Channel providers must be a subset of proposed providers");
            bool acceptsReceive = (acceptedDirections & _receiveMask) != 0;
            bool acceptsSend = (acceptedDirections & _sendMask) != 0;
            ulong localCredit = acceptsReceive ? ReceiveCredit : 0UL;
            ulong remoteCredit = acceptsSend ? proposal.InitialCredit : 0UL;
            ulong credit0 = _receiveDirection == 0 ? localCredit : remoteCredit;
            ulong credit1 = _receiveDirection == 1 ? localCredit : remoteCredit;

            writer.Write(id.ToByteArray(bigEndian: true));
            writer.Write((byte)1);
            writer.Write(Guid.NewGuid().ToByteArray(bigEndian: true));
            writer.Write(1UL);
            writer.Write(acceptedDirections);
            writer.Write((byte)encodedProviders.Count);
            foreach (byte[] item in encodedProviders) WriteField(writer, item);
            writer.Write(credit0);
            writer.Write(credit1);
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

    internal (byte Scope, ulong Id, ushort Reason) ReadNotice(byte[] output)
    {
        var body = ReadOutput(10, output);
        if (body.Length != 12) throw new InvalidDataException("Invalid Channel notice");
        return (body[0], BinaryPrimitives.ReadUInt64LittleEndian(body[1..]), BinaryPrimitives.ReadUInt16LittleEndian(body[9..]));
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

    private static byte[] EncodeIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
            throw new ArgumentException("Invalid Channel identifier");
        byte[] bytes = Utf8.GetBytes(value);
        if (bytes.Length is < 1 or > 128)
            throw new ArgumentException("Invalid Channel identifier length");
        return bytes;
    }

    private static List<byte[]> EncodeProviders(IReadOnlyList<string> providers)
    {
        if (providers is null || providers.Count is < 1 or > 16)
            throw new ArgumentException("Channel requires 1 to 16 unique providers", nameof(providers));
        var encoded = new List<byte[]>(providers.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string item in providers)
        {
            if (!seen.Add(item))
                throw new ArgumentException("Duplicate Channel provider", nameof(providers));
            encoded.Add(EncodeIdentifier(item));
        }
        return encoded;
    }

    private static void WriteField(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(checked((ushort)bytes.Length));
        writer.Write(bytes);
    }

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
