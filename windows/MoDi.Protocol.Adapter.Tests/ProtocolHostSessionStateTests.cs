using System.Buffers.Binary;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;
using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostSessionStateTests
{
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

    private static ProtocolHostAdmission.Request Prepared(byte[] instance, ProtocolHostIo io, byte[] grant, ulong revision)
    {
        byte[] body = new byte[231];
        BinaryPrimitives.WriteUInt64LittleEndian(body, 1);
        body[8] = 2;
        body.AsSpan(9, 16).Fill(9);
        body.AsSpan(25, 32).Fill(2);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(57), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(59), 32);
        body[93] = 2;
        body[94] = 1;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(159), 90);
        grant.CopyTo(body, 167);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(183), revision);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(191), ulong.MaxValue);
        return new ProtocolHostAdmission(io, instance).Read(io.Command(3, body));
    }
}
