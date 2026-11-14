using System.Buffers.Binary;
using MoDi.App.Contracts.Channels;

namespace MoDi.Protocol.Adapter;

/// <summary>Converts the exact bounded native delivery to a managed snapshot and a scoped release.</summary>
internal sealed class ProtocolHostMessage
{
    private readonly ProtocolHostIo _io;
    private readonly byte[] _instance, _business;
    private readonly uint _channel, _maxPayload;
    private readonly byte _direction;

    internal ProtocolHostMessage(ProtocolHostIo io, ReadOnlySpan<byte> instance, uint channel,
        ReadOnlySpan<byte> business, byte direction, uint maxPayload)
    {
        if (instance.Length != 16 || business.Length != 16 || channel == 0 || direction > 1 ||
            instance.IndexOfAnyExcept((byte)0) < 0 || business.IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid native message scope");
        _io = io;
        _instance = instance.ToArray();
        _business = business.ToArray();
        _channel = channel;
        _direction = direction;
        _maxPayload = maxPayload;
    }

    internal sealed record Delivery(ProtocolHostMessage Owner, ulong Lease, ChannelMessage Message);

    internal Delivery Read(ReadOnlyMemory<byte> output)
    {
        var bytes = output.Span;
        if (bytes.Length < 73 || BinaryPrimitives.ReadUInt16LittleEndian(bytes) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) != 6 ||
            !bytes.Slice(12, 16).SequenceEqual(_instance) ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]) != bytes.Length - 32 ||
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[40..]) != _channel ||
            !bytes.Slice(44, 16).SequenceEqual(_business) || bytes[60] != _direction)
            throw new InvalidDataException("Invalid native message scope");
        ulong lease = BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]);
        ulong number = BinaryPrimitives.ReadUInt64LittleEndian(bytes[61..]);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[69..]);
        if (lease == 0 || number == 0 || size > _maxPayload || size != bytes.Length - 73)
            throw new InvalidDataException("Invalid native message delivery");
        return new(this, lease, new(output[73..], ChannelSequence.From(number, 64)));
    }

    internal byte[] Release(Delivery delivery)
    {
        if (!ReferenceEquals(delivery.Owner, this)) throw new ArgumentException("Foreign message delivery");
        Span<byte> body = stackalloc byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(body, delivery.Lease);
        _business.CopyTo(body[8..]);
        return _io.Command(7, body);
    }
}
