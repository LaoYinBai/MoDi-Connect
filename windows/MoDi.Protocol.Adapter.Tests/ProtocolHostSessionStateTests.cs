using System.Buffers.Binary;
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
        state.AcceptHostCommit(instance, 1);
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
        state.AcceptHostCommit(grant, 3);
        state.Observe(io.Command(7, [6, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Authenticating, state.Phase);
        byte[] path = new byte[45];
        BinaryPrimitives.WriteUInt32LittleEndian(path, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(path.AsSpan(36), 2);
        path[44] = 4;
        var ready = io.Command(16, path);
        state.Observe(ready);
        Assert.Equal(ProtocolSessionPhase.Authenticated, state.Phase);
        Assert.False(state.Withdraw(grant, 2));
        Assert.True(state.Withdraw(grant, 3));
        Assert.Throws<InvalidDataException>(() => state.Observe(ready));
        state.Observe(io.Command(16, path));
        Assert.Equal(ProtocolSessionPhase.Revoked, state.Phase);
        state.Observe(io.Command(7, [10, 0, 0]));
        Assert.Equal(ProtocolSessionPhase.Closed, state.Phase);
    }
}
