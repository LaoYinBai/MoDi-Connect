using System.Buffers.Binary;
using MoDi.App.Contracts.Transports;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostEntropyTests
{
    [Fact]
    public void Host_answers_only_bounded_live_requests_for_the_exact_instance()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => Task.FromResult(new TransportSendReceipt(0)), _ => Task.CompletedTask);
        int fills = 0;
        var entropy = new ProtocolHostEntropy(io, bytes => { fills++; bytes.AsSpan().Fill(7); });
        byte[] body = new byte[20];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 11);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(10), 16);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(12), 15);
        var request = io.Command(13, body);
        var expired = entropy.Complete(request, 15);
        Assert.Equal(44, expired.Length);
        Assert.Equal(0, fills);
        var result = entropy.Complete(request, 14);
        Assert.Equal(20, BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(2)));
        Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(result.AsSpan(32)));
        Assert.Equal(4, BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(40)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(42)));
        Assert.All(result[44..], value => Assert.Equal(7, value));
        foreach (int field in new[] { 12, 40, 42 })
        {
            var invalid = request.ToArray(); invalid[field] ^= 2;
            Assert.Throws<InvalidDataException>(() => entropy.Complete(invalid, 14));
        }
        Assert.Equal(1, fills);
    }
}
