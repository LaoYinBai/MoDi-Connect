using System.Buffers.Binary;
using MoDi.App.Contracts.Channels;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostMessageTests
{
    [Fact]
    public void Only_the_exact_bounded_delivery_issues_a_release_receipt()
    {
        byte[] owner = Enumerable.Repeat((byte)5, 16).ToArray();
        byte[] business = Enumerable.Repeat((byte)7, 16).ToArray();
        var io = new ProtocolHostIo(owner, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var reader = new ProtocolHostMessage(io, owner, 3, business, 1, 5);
        byte[] body = new byte[46];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 11);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), 3);
        business.CopyTo(body, 12);
        body[28] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(29), ulong.MaxValue - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(37), 5);
        "hello"u8.CopyTo(body.AsSpan(41));
        foreach (int field in new[] { 8, 12, 28, 37 })
        {
            body[field] ^= 1;
            Assert.Throws<InvalidDataException>(() => reader.Read(io.Command(6, body)));
            body[field] ^= 1;
        }
        Assert.Throws<InvalidDataException>(() => reader.Read(io.Command(8, body)));
        var foreign = io.Command(6, body);
        foreign[12] ^= 1;
        Assert.Throws<InvalidDataException>(() => reader.Read(foreign));
        var delivery = reader.Read(io.Command(6, body));
        Assert.Equal("hello"u8.ToArray(), delivery.Message.Payload.ToArray());
        Assert.Equal(ChannelSequence.From(ulong.MaxValue - 1, 64), delivery.Message.Sequence);
        var release = reader.Release(delivery);
        Assert.Equal(7, BinaryPrimitives.ReadUInt16LittleEndian(release.AsSpan(2)));
        Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(release.AsSpan(32)));
        Assert.Equal(business, release[40..]);
        var other = new ProtocolHostMessage(io, owner, 3, business, 1, 5);
        Assert.Throws<ArgumentException>(() => other.Release(delivery));
    }
}
