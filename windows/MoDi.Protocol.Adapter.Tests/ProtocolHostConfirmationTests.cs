using System.Buffers.Binary;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostConfirmationTests
{
    [Fact]
    public void Explicit_confirmation_expires_and_cannot_be_reused_by_another_scope()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var confirmation = new ProtocolHostConfirmation(io);
        byte[] body = new byte[54];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 11);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(8), 15);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 1000);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(18), 3456);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(20), 9191);
        body.AsSpan(22, 32).Fill(9);
        var output = io.Command(4, body);
        var evidence = confirmation.Read(output);
        Assert.Equal((1000, 3456, 9191), evidence.Digits);
        Assert.Equal(0, confirmation.Respond(evidence, true, 15)[40]);
        var accepted = confirmation.Respond(evidence, true, 14);
        Assert.Equal(1, accepted[40]);
        Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(accepted.AsSpan(32)));
        Assert.Equal(0, confirmation.Respond(evidence, false, 14)[40]);
        Assert.Throws<ArgumentException>(() => new ProtocolHostConfirmation(io).Respond(evidence, true, 14));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 999);
        Assert.Throws<InvalidDataException>(() => confirmation.Read(io.Command(4, body)));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 1000);
        body.AsSpan(22).Clear();
        Assert.Throws<InvalidDataException>(() => confirmation.Read(io.Command(4, body)));
        output[12] ^= 1;
        Assert.Throws<InvalidDataException>(() => confirmation.Read(output));
    }
}
