using System.Buffers.Binary;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostSessionStateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Joint_ready_waits_for_durable_confirmation(bool writeFails)
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        int confirmations = 0;
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, instance, 1), () =>
        {
            confirmations++;
            Assert.Null(state.VerifiedPeer);
            if (writeFails) throw new IOException("Disk unavailable");
        });
        state.Observe(io.Command(7, [6, 0, 0]));
        Assert.Null(state.VerifiedPeer);
        Assert.Equal(0, confirmations);
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        if (writeFails)
        {
            Assert.Throws<IOException>(() => state.Observe(io.Command(16, path)));
            Assert.Equal(ProtocolSessionPhase.Failed, state.Phase);
            Assert.Null(state.VerifiedPeer);
            Assert.NotNull(state.PrepareWithdrawal(io));
        }
        else
        {
            state.Observe(io.Command(16, path));
            state.Observe(io.Command(16, path));
            Assert.NotNull(state.VerifiedPeer);
        }
        Assert.Equal(1, confirmations);
    }

    [Fact]
    public void Native_session_deadline_revokes_authentication_before_cleanup_completes()
    {
        var instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, instance, 1));
        state.Observe(io.Command(7, [6, 0, 0]));
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        state.Observe(io.Command(16, path));
        Assert.Equal(ProtocolSessionPhase.Authenticated, state.Phase);
        byte[] failure = new byte[12];
        failure[9] = 9;
        state.Observe(io.Command(10, failure));
        Assert.Equal(ProtocolSessionPhase.Failed, state.Phase);
        state.Observe(io.Command(7, [10, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Closed, state.Phase);
    }

    [Fact]
    public void Ready_requires_the_owned_commit_and_path_then_withdrawal_wins_over_late_state()
    {
        var instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var grant = Enumerable.Repeat((byte)7, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        state.Observe(io.Command(7, [5, 0, 0]));
        byte[] foreign = Enumerable.Repeat((byte)9, 16).ToArray();
        var foreignIo = new ProtocolHostIo(foreign, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        Assert.Throws<ArgumentException>(() => state.AcceptHostCommit(Prepared(foreign, foreignIo, grant, 3)));
        state.AcceptHostCommit(Prepared(instance, io, grant, 3));
        state.Observe(io.Command(7, [6, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Authenticating, state.Phase);
        Assert.Null(state.VerifiedPeer);
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        var ready = io.Command(16, path);
        state.Observe(ready);
        Assert.Equal(ProtocolSessionPhase.Authenticated, state.Phase);
        Assert.Equal(PeerId.Parse(Convert.ToHexStringLower(Enumerable.Repeat((byte)2, 32).ToArray())), state.VerifiedPeer);
        Assert.False(state.Withdraw(grant, 2));
        Assert.True(state.Withdraw(grant, 3));
        Assert.Null(state.VerifiedPeer);
        Assert.Throws<InvalidDataException>(() => state.Observe(ready));
        state.Observe(io.Command(16, path));
        Assert.Equal(ProtocolSessionPhase.Revoked, state.Phase);
        state.Observe(io.Command(7, [10, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Closed, state.Phase);
    }

    [Fact]
    public async Task Host_commit_is_published_once_only_after_native_accepts_the_exact_receipt()
    {
        var instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var signer = new ProtocolHostSignature(io, instance, "unused"u8, (_, _) => throw new InvalidOperationException());
        var state = new ProtocolHostSessionState(instance);
        state.Observe(io.Command(7, [5, 0, 0]));
        var prepared = Prepared(instance, io, instance, 7);
        var bytes = prepared.Owner.Approve(prepared, prepared.Prepared!, 1);
        int calls = 0, submissions = 0, commits = 0;

        ProtocolHostDriver Run(int terminalStatus)
        {
            byte[]? output = io.Command(3, []);
            int attempt = 0;
            return new(io, signer, () => Interlocked.Exchange(ref output, null),
                (receipt, _) =>
                {
                    Assert.Same(bytes, receipt);
                    submissions++;
                    return ++attempt == 1 ? 5 : terminalStatus;
                }, () => 1, (_, _, _, _) =>
                {
                    calls++;
                    return Task.FromResult<ProtocolHostReceipt?>(new(bytes, () =>
                    {
                        commits++;
                        state.AcceptHostCommit(prepared);
                    }));
                });
        }

        var rejected = Run(4);
        Assert.True(await rejected.DrainAsync(4, default));
        Assert.Equal(0, commits);
        await Assert.ThrowsAsync<IOException>(() => rejected.DrainAsync(4, default));
        Assert.Equal(0, commits);
        Assert.False(await rejected.DrainAsync(4, default));
        Assert.Equal(2, submissions);

        var accepted = Run(0);
        Assert.True(await accepted.DrainAsync(4, default));
        Assert.Equal(0, commits);
        Assert.False(await accepted.DrainAsync(4, default));
        Assert.False(await accepted.DrainAsync(4, default));
        Assert.Equal(1, commits);
        Assert.Equal(2, calls);
        Assert.Equal(4, submissions);
    }

    [Fact]
    public void Path_revocation_requires_the_exact_nonce_usage_and_generation()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, instance, 1));
        state.Observe(io.Command(7, [6, 0, 0]));
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        state.Observe(io.Command(16, path));
        path[44] = 5;
        foreach (int field in new[] { 4, 20, 36 })
        {
            path[field] ^= 1;
            state.Observe(io.Command(16, path));
            Assert.Equal(ProtocolSessionPhase.Authenticated, state.Phase);
            path[field] ^= 1;
        }
        state.Observe(io.Command(16, path));
        Assert.Equal(ProtocolSessionPhase.Authenticating, state.Phase);
    }

    [Fact]
    public void A_withdrawal_command_reuses_the_exact_active_grant_until_native_accepts_it()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        byte[] grant = Enumerable.Repeat((byte)7, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        Assert.Null(state.PrepareWithdrawal(io));
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, grant, 7));
        var pending = Assert.IsType<ProtocolHostReceipt>(state.PrepareWithdrawal(io));
        Assert.Equal(21, BinaryPrimitives.ReadUInt16LittleEndian(pending.Command.AsSpan(2)));
        Assert.Equal(grant, pending.Command[32..48]);
        Assert.Equal(7UL, BinaryPrimitives.ReadUInt64LittleEndian(pending.Command.AsSpan(48)));
        Assert.Equal(ProtocolSessionPhase.Revoked, state.Phase);
        Assert.Same(pending, state.PrepareWithdrawal(io));
        pending.Accepted!();
        Assert.Equal(ProtocolSessionPhase.Revoked, state.Phase);
        Assert.Null(state.PrepareWithdrawal(io));
        state.Observe(io.Command(7, [9, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Failed, state.Phase);
        Assert.Null(state.VerifiedPeer);
        state.Observe(io.Command(7, [10, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Closed, state.Phase);
    }

    [Fact]
    public void Ready_after_recovery_requires_new_schedulable_path_evidence()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, instance, 1));
        state.Observe(io.Command(7, [6, 0, 0]));
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        state.Observe(io.Command(16, path));
        Assert.NotNull(state.VerifiedPeer);
        state.Observe(io.Command(7, [7, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Recovering, state.Phase);
        state.Observe(io.Command(7, [6, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Recovering, state.Phase);
        Assert.Null(state.VerifiedPeer);
        BinaryPrimitives.WriteUInt32LittleEndian(path, 2);
        path.AsSpan(4, 16).Fill(8);
        state.Observe(io.Command(16, path));
        Assert.NotNull(state.VerifiedPeer);
    }

    [Fact]
    public void Recovery_requires_the_accepted_cycle_and_preserves_the_native_completion_time()
    {
        byte[] instance = Enumerable.Repeat((byte)5, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 2, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var state = new ProtocolHostSessionState(instance);
        byte[] cycle = Enumerable.Repeat((byte)6, 16).ToArray();
        byte[] completion = new byte[33];
        completion[0] = 2;
        cycle.CopyTo(completion, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(completion.AsSpan(17), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(completion.AsSpan(25), 31);
        state.Observe(io.Command(7, [5, 0, 0]));
        state.AcceptHostCommit(Prepared(instance, io, instance, 1));
        state.Observe(io.Command(7, [6, 0, 0]));
        Assert.Throws<InvalidDataException>(() => state.Observe(io.Command(17, completion), 50));

        state.Observe(io.Command(7, [7, 0, 0]));
        var evidence = new List<(ulong, ulong)>();
        var recovery = state.PrepareFreshRecovery(io, cycle, 30, [], (generation, time) => evidence.Add((generation, time)));
        Assert.Equal(Enumerable.Repeat((byte)3, 32).ToArray(), recovery.Command[113..145]);
        recovery.Accepted!();
        state.Observe(io.Command(7, [6, 0, 0]));
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 2);
        path.AsSpan(4, 16).Fill(3);
        path.AsSpan(20, 16).Fill(4);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        state.Observe(io.Command(16, path));
        Assert.Equal(ProtocolSessionPhase.Recovering, state.Phase);
        completion[1] ^= 1;
        Assert.Throws<InvalidDataException>(() => state.Observe(io.Command(17, completion), 50));
        completion[1] ^= 1;
        Assert.Throws<InvalidDataException>(() => state.Observe(io.Command(17, completion), 30));
        Assert.Empty(evidence);
        state.Observe(io.Command(17, completion), 50);
        Assert.Equal((1UL, 31UL), Assert.Single(evidence));
        Assert.Equal(ProtocolSessionPhase.Authenticated, state.Phase);
        Assert.Throws<InvalidDataException>(() => state.Observe(io.Command(17, completion), 51));

        state.Observe(io.Command(7, [7, 0, 0]));
        state.TrackAcceptedRecovery(2, cycle, 60, (_, _) => throw new InvalidOperationException("Late evidence"));
        Assert.True(state.Withdraw(instance, 1));
        state.Observe(io.Command(17, completion), 61);
        Assert.Equal(ProtocolSessionPhase.Revoked, state.Phase);
    }

    private static ProtocolHostAdmission.Request Prepared(byte[] instance, ProtocolHostIo io, byte[] grant, ulong revision)
    {
        byte[] body = new byte[231];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 1);
        body[8] = 2;
        body.AsSpan(9, 16).Fill(9);
        body.AsSpan(25, 32).Fill(2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(57), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(59), 32);
        body.AsSpan(61, 32).Fill(3);
        body[93] = 2;
        body[94] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(159), 90);
        grant.CopyTo(body, 167);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(183), revision);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(191), ulong.MaxValue);
        return new ProtocolHostAdmission(io, instance).Read(io.Command(3, body));
    }
}
