using System.Buffers.Binary;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostConfirmationTests
{
    [Fact]
    public async Task Native_stop_discards_unsubmitted_maintenance_and_drains_completion()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var signer = new ProtocolHostSignature(io, instance, [1], (_, _) => throw new InvalidOperationException());
        var output = new Queue<byte[]>();
        int maintenance = 0, submitted = 0;
        bool stopped = false, completed = false;
        await using var driver = new ProtocolHostDriver(io, signer, () => output.TryDequeue(out var next) ? next : null,
            (command, _) =>
            {
                submitted++;
                var opcode = BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(2));
                Assert.Equal(stopped ? 11 : 21, opcode);
                return stopped ? 0 : 5;
            }, () => 12, (_, _, _, _) => Task.FromResult<ProtocolHostReceipt?>(new(io.Command(11, []), () => completed = true)),
            beforePoll: () =>
            {
                maintenance++;
                return new(io.Command(21, []), () => throw new InvalidOperationException("Unsubmitted maintenance committed"));
            });
        Assert.True(await driver.DrainAsync(1, default));
        await driver.RequestStopAsync(() =>
        {
            stopped = true;
            output.Enqueue(io.Command(7, []));
        }, default);
        Assert.False(await driver.DrainAsync(2, default));
        Assert.True(completed);
        Assert.Equal(1, maintenance);
        Assert.Equal(2, submitted);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task Cancelled_pairing_authority_cannot_resume_after_backpressure(ushort opcode)
    {
        using var attempt = new CancellationTokenSource();
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var signer = new ProtocolHostSignature(io, instance, [1], (_, _) => throw new InvalidOperationException());
        var output = new Queue<byte[]>([io.Command(opcode, [])]);
        int submitted = 0, applied = 0;
        await using var driver = new ProtocolHostDriver(io, signer, () => output.TryDequeue(out var next) ? next : null,
            (_, _) => ++submitted == 1 ? 5 : 0, () => 12,
            (_, _, _, _) => Task.FromResult<ProtocolHostReceipt?>(new(io.Command(10, []), () => applied++)));
        Assert.True(await driver.DrainAsync(1, attempt.Token));
        attempt.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => driver.DrainAsync(1, default));
        Assert.Equal(1, submitted);
        Assert.Equal(0, applied);
        Assert.False(await driver.DrainAsync(1, default));
    }

    [Fact]
    public async Task Pake_verifier_setup_keeps_one_reserved_receipt_across_backpressure_then_wipes_it()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        byte[] parameters = new byte[46];
        parameters.AsSpan(0, 16).Fill(8);
        byte[] body = new byte[114];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 21);
        body[8] = 3; body[9] = 1;
        body.AsSpan(10, 32).Fill(2);
        body.AsSpan(42, 16).Fill(8);
        body.AsSpan(58, 32).Fill(4);
        body.AsSpan(90, 16).Fill(5);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(106), 30);
        byte[] request = io.Command(14, body);
        byte[] material = Enumerable.Repeat((byte)7, 97).ToArray();
        Assert.Equal(nameof(ProtocolHostReceipt), new ProtocolHostReceipt(material, Sensitive: true).ToString());
        int reservations = 0;
        var verifier = new ProtocolHostPakeVerifier(io, parameters, (scope, digest, use) =>
        {
            reservations++;
            Assert.Equal(string.Concat(Enumerable.Repeat("08", 16)), scope.RegistrationId);
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(parameters)), digest);
            use(material);
            return true;
        });
        Assert.Equal(43, verifier.Complete(request, 30).Command.Length);
        Assert.Equal(0, reservations);
        var queue = new Queue<byte[]>([request]);
        int submissions = 0;
        byte[]? borrowed = null;
        var signer = new ProtocolHostSignature(io, instance, [1], (_, _) => throw new InvalidOperationException());
        await using var driver = new ProtocolHostDriver(io, signer, () => queue.TryDequeue(out var next) ? next : null,
            (command, _) =>
            {
                borrowed = command;
                Assert.Equal(19, BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(2)));
                Assert.Equal(21UL, BinaryPrimitives.ReadUInt64LittleEndian(command.AsSpan(32)));
                Assert.Equal(new byte[] { 3, 148, 0, 2, 46, 0 }, command[40..46]);
                Assert.Equal(material, command[^material.Length..]);
                return ++submissions == 1 ? 5 : 0;
            }, () => 29, (_, _, _, _) => throw new InvalidOperationException(), pakeVerifier: verifier);
        Assert.True(await driver.DrainAsync(4, default));
        Assert.Equal(1, reservations);
        Assert.Contains((byte)7, borrowed!);
        Assert.False(await driver.DrainAsync(4, default));
        Assert.Equal(2, submissions);
        Assert.Equal(1, reservations);
        Assert.All(borrowed!, value => Assert.Equal(0, value));

        var abandoned = new Queue<byte[]>([request]);
        await using var stopped = new ProtocolHostDriver(io, signer, () => abandoned.TryDequeue(out var next) ? next : null,
            (command, _) => { borrowed = command; return 5; }, () => 29, (_, _, _, _) => throw new InvalidOperationException(),
            pakeVerifier: verifier);
        Assert.True(await stopped.DrainAsync(1, default));
        Assert.Contains((byte)7, borrowed!);
        await stopped.DisposeAsync();
        Assert.All(borrowed!, value => Assert.Equal(0, value));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stopped.DrainAsync(1, default));
    }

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
        var consent = new ProtocolHostQrPairing(io, string.Concat(Enumerable.Repeat("03", 16)), null,
            _ => new byte[135], proposal =>
        {
            calls++;
            Assert.Equal(string.Concat(Enumerable.Repeat("02", 32)), proposal.Peer.Value);
            Assert.Equal(string.Concat(Enumerable.Repeat("03", 16)), proposal.RegistrationId);
            Assert.Equal(string.Concat(Enumerable.Repeat("04", 32)), proposal.BindingDigest);
            Assert.Equal(string.Concat(Enumerable.Repeat("05", 16)), proposal.Attempt);
            return true;
        });
        Assert.Equal(0, consent.Complete(request, 30).Command[43]);
        Assert.Equal(0, consent.Complete(request, 29).Command[43]);
        Assert.Equal(0, calls);
        var foreign = request.ToArray();
        foreign[12] ^= 1;
        Assert.Throws<InvalidDataException>(() => consent.Complete(foreign, 29));
        var fetch = request.ToArray();
        fetch[41] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(fetch.AsSpan(32), 10);
        var fetchReceipt = consent.Complete(fetch, 29);
        Assert.True(fetchReceipt.Sensitive);
        Assert.Equal(0, consent.Complete(request, 29).Command[43]);
        fetchReceipt.Accepted!();
        fetchReceipt.ClearSensitiveCommand();
        var foreignAttempt = request.ToArray();
        foreignAttempt[122] ^= 1;
        Assert.Equal(0, consent.Complete(foreignAttempt, 29).Command[43]);
        var output = new Queue<byte[]>([request]);
        var signer = new ProtocolHostSignature(io, instance, [1], (_, _) => throw new InvalidOperationException());
        var driver = new ProtocolHostDriver(io, signer, () => output.TryDequeue(out var item) ? item : null, (command, _) =>
        {
            Assert.Equal(19, BinaryPrimitives.ReadUInt16LittleEndian(command.AsSpan(2)));
            Assert.Equal(11UL, BinaryPrimitives.ReadUInt64LittleEndian(command.AsSpan(32)));
            Assert.Equal(new byte[] { 1, 1, 0, 1 }, command[40..]);
            return 0;
        }, () => 29, (_, _, _, _) => throw new InvalidOperationException(), qrPairing: consent);
        Assert.False(await driver.DrainAsync(4, default));
        Assert.Equal(0, consent.Complete(request, 29).Command[43]);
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
