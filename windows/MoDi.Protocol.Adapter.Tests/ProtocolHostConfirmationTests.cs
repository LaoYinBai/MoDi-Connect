using System.Buffers.Binary;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostConfirmationTests
{
    [Fact]
    public async Task Qr_consumption_receipt_runs_only_for_the_exact_active_native_owner()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        byte[] body = new byte[114];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 11);
        body[8] = 1;
        body[9] = 2;
        body.AsSpan(10, 32).Fill(2);
        body.AsSpan(42, 16).Fill(3);
        body.AsSpan(58, 32).Fill(4);
        body.AsSpan(90, 16).Fill(5);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(106), 30);
        byte[] request = io.Command(14, body);
        int calls = 0;
        var consent = new ProtocolHostQrConsumption(io, (proposal, _) =>
        {
            calls++;
            Assert.Equal(string.Concat(Enumerable.Repeat("02", 32)), proposal.Peer.Value);
            Assert.Equal(string.Concat(Enumerable.Repeat("03", 16)), proposal.InvitationId);
            Assert.Equal(string.Concat(Enumerable.Repeat("04", 32)), proposal.BindingDigest);
            Assert.Equal(string.Concat(Enumerable.Repeat("05", 16)), proposal.Attempt);
            return Task.FromResult(true);
        });
        Assert.Equal(0, (await consent.CompleteAsync(request, 30, default)).Command[43]);
        Assert.Equal(0, calls);
        var foreign = request.ToArray();
        foreign[12] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => consent.CompleteAsync(foreign, 29, default));
        var output = new Queue<byte[]>([request]);
        var signer = new ProtocolHostSignature(io, instance, [1], (_, _) => throw new InvalidOperationException());
        var driver = new ProtocolHostDriver(io, signer, () => output.TryDequeue(out var item) ? item : null, (command, _) =>
        {
            Assert.Equal(19, BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(2)));
            Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(command.AsSpan(32)));
            Assert.Equal(new byte[] { 1, 1, 0, 1 }, command[40..]);
            return 0;
        }, () => 29, (_, _, _, _) => throw new InvalidOperationException(), qrConsumption: consent);
        Assert.False(await driver.DrainAsync(4, default));
        Assert.Equal(1, calls);

    }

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
