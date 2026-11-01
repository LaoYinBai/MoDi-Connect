using System.Runtime.CompilerServices;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class ProtocolConnectionUsageTests
{
    private static readonly PeerId Peer = PeerId.Parse("remote");
    private static BusinessInstanceRequest Request() => new(BusinessInstanceId.New(), BusinessScope.ForPeer(Peer), ExecutionGeneration.From(1));
    private static (SessionRegistry Sessions, SessionRegistry.SessionHandle Session, ConnectionLeasePool Pool) Topology()
    { var sessions = new SessionRegistry(PeerId.Parse("local")); return (sessions, sessions.Open(Peer, PluginInstanceId.New()), new(sessions)); }
    [Fact]
    public async Task Protocol_byte_usage_has_actual_binding_and_release_preserves_other_business_usage()
    {
        var (_, session, pool) = Topology(); var wire = new Wire(); var physical = pool.Register(Peer, wire);
        var protocolScope = new OwnedResourceScope(); var fileScope = new OwnedResourceScope(); var owner = PluginInstanceId.New();
        var bytes = await physical.AcquireProtocolUsageAsync(protocolScope, session, owner);
        Assert.Equal(owner, bytes.OwnerId); Assert.Equal(session.GetSnapshot().Id, bytes.Binding.SessionId);
        Assert.Equal(session.GetSnapshot().Connections.Single().BindingGeneration, bytes.Binding.ConnectionGeneration);
        Assert.Equal(Peer, bytes.Binding.ExpectedPeer); Assert.Equal(PeerId.Parse("local"), bytes.Binding.LocalPeer);
        var file = await physical.AcquireAsync(fileScope, session, PluginInstanceId.New(), Request(), CapabilityId.Parse("test.file"));
        Assert.Equal(3, (await bytes.SendAsync(new byte[] { 1, 2, 3 }, default)).BytesTransferred);
        await using (var input = bytes.ReceiveAsync(default).GetAsyncEnumerator()) { Assert.True(await input.MoveNextAsync()); Assert.Equal(new byte[] { 4, 5 }, input.Current.ToArray()); }
        await protocolScope.StopAsync(default); Assert.False(bytes.IsActive); Assert.Equal(0, wire.Closes);
        Assert.Equal(ConnectionUsePhase.Active, file.GetSnapshot().Phase); Assert.Single(session.GetSnapshot().Connections);
        await Assert.ThrowsAnyAsync<Exception>(() => bytes.SendAsync(new byte[] { 1 }, default));
        await fileScope.StopAsync(default); Assert.Equal(1, wire.Closes); Assert.Empty(session.GetSnapshot().Connections);
    }
    [Fact]
    public async Task A_physical_connection_has_one_protocol_io_owner_and_no_parallel_raw_scheduler()
    {
        var (_, session, pool) = Topology(); var wire = new Wire(); var physical = pool.Register(Peer, wire); var scope = new OwnedResourceScope();
        await physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New());
        await Assert.ThrowsAsync<InvalidOperationException>(() => physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New()));
        Assert.Throws<InvalidOperationException>(() => physical.GetOrCreateFrameScheduler(8192, 4096));
        await scope.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Stop_waits_for_real_owned_io_cleanup_without_closing_another_business_connection()
    {
        var (_, session, pool) = Topology(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire { Send = async (_, token) => { entered.SetResult(); try { await Task.Delay(Timeout.Infinite, token); }
            finally { await cleanup.Task; } return new(0); } };
        var physical = pool.Register(Peer, wire); var scope = new OwnedResourceScope(); var otherScope = new OwnedResourceScope();
        var bytes = await physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New());
        await physical.AcquireAsync(otherScope, session, PluginInstanceId.New(), Request(), CapabilityId.Parse("test.other"));
        var send = bytes.SendAsync(new byte[] { 1 }, default); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = bytes.ReleaseAsync(default); Assert.False(stopping.IsCompleted); Assert.Equal(0, wire.Closes);
        cleanup.SetResult(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send); await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, wire.Closes); await scope.StopAsync(default); await otherScope.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Foreign_session_is_rejected_and_failed_close_is_retained_as_cleanup_failure()
    {
        var (_, session, pool) = Topology(); var wire = new Wire { FailClose = true }; var physical = pool.Register(Peer, wire); var scope = new OwnedResourceScope();
        var foreign = new SessionRegistry(PeerId.Parse("local")).Open(Peer, PluginInstanceId.New());
        await Assert.ThrowsAsync<InvalidOperationException>(() => physical.AcquireProtocolUsageAsync(scope, foreign, PluginInstanceId.New()));
        var bytes = await physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New());
        await Assert.ThrowsAsync<IOException>(() => bytes.ReleaseAsync(default)); Assert.False(bytes.IsActive); Assert.Single(session.GetSnapshot().Connections);
        await Assert.ThrowsAsync<InvalidOperationException>(() => physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New()));
        await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(default)); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Pool_shutdown_cancels_and_drains_the_single_reader_and_rejects_a_competing_reader()
    {
        var (_, session, pool) = Topology(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire { Reading = entered }; var physical = pool.Register(Peer, wire); var scope = new OwnedResourceScope();
        var bytes = await physical.AcquireProtocolUsageAsync(scope, session, PluginInstanceId.New());
        await using var first = bytes.ReceiveAsync(default).GetAsyncEnumerator(); var receive = first.MoveNextAsync().AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using (var competing = bytes.ReceiveAsync(default).GetAsyncEnumerator())
            await Assert.ThrowsAsync<InvalidOperationException>(() => competing.MoveNextAsync().AsTask());
        var closing = pool.CloseAsync(default); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        await closing.WaitAsync(TimeSpan.FromSeconds(5)); await scope.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
    private sealed class Wire : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("test.wan"), TransportDeliveryMode.Message, 4096);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public int Closes; public bool FailClose;
        public Func<ReadOnlyMemory<byte>, CancellationToken, Task<TransportSendReceipt>>? Send;
        public TaskCompletionSource? Reading;
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken token) => Send?.Invoke(payload, token) ?? Task.FromResult(new TransportSendReceipt(payload.Length));
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync([EnumeratorCancellation] CancellationToken token)
        { token.ThrowIfCancellationRequested(); if (Reading != null) { Reading.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            yield return new byte[] { 4, 5 }; await Task.CompletedTask; }
        public Task CloseAsync(CancellationToken token) { Closes++; if (FailClose) throw new IOException("Synthetic close failure"); State = TransportConnectionState.Closed; return Task.CompletedTask; }
    }
}
