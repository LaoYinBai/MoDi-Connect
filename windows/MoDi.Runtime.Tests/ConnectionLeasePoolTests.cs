using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class ConnectionLeasePoolTests
{
    private static BusinessInstanceRequest Request(PeerId peer) => new(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1));
    [Fact]
    public async Task Acquire_racing_last_release_never_reuses_a_closing_connection()
    {
        for (var index = 0; index < 32; index++)
        {
            var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
            var wire = new FakeConnection(); var owner = new ConnectionLeasePool(sessions).Register(peer, wire); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
            var first = await owner.AcquireAsync(a, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = Task.Run(async () => { await start.Task; await first.ReleaseAsync(CancellationToken.None); });
            var acquire = Task.Run(async () => { await start.Task; try { return await owner.AcquireAsync(b, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file")); } catch (InvalidOperationException) { return null; } });
            start.SetResult(); var second = await acquire; await release;
            if (second != null) { Assert.Equal(0, wire.CloseCalls); await second.ReleaseAsync(CancellationToken.None); }
            Assert.Equal(1, wire.CloseCalls); Assert.Empty(session.GetSnapshot().Connections); await a.StopAsync(CancellationToken.None); await b.StopAsync(CancellationToken.None);
        }
    }
    [Fact]
    public async Task Pool_shutdown_starts_other_cleanup_even_when_one_connection_is_stuck()
    {
        var peer = PeerId.Parse("remote"); var pool = new ConnectionLeasePool(new SessionRegistry(PeerId.Parse("local")));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.Register(peer, new FakeConnection(async () => { entered.TrySetResult(); await finish.Task; }));
        pool.Register(peer, new FakeConnection(() => { otherClosed.TrySetResult(); return Task.CompletedTask; }));
        var closing = pool.CloseAsync(CancellationToken.None);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await otherClosed.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(closing.IsCompleted); }
        finally { finish.TrySetResult(); await closing; }
    }
    [Fact]
    public async Task Registration_and_rollback_errors_are_both_retained()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var scope = new OwnedResourceScope(); await scope.StopAsync(CancellationToken.None);
        var pool = new ConnectionLeasePool(sessions); var owner = pool.Register(peer, new FakeConnection(() => Task.FromException(new IOException("rollback failed"))));
        var error = await Assert.ThrowsAsync<AggregateException>(() => owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio")));
        Assert.Contains(error.InnerExceptions, e => e is InvalidOperationException); Assert.Contains(error.InnerExceptions, e => e is IOException);
        Assert.Single(session.GetSnapshot().Connections); await Assert.ThrowsAsync<AggregateException>(() => pool.CloseAsync(CancellationToken.None));
    }
    [Fact]
    public async Task Pool_shutdown_closes_unused_and_shared_connections_and_rejects_new_registration()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(sessions);
        var unused = new FakeConnection(); var used = new FakeConnection(); pool.Register(peer, unused);
        var session = sessions.Open(peer, PluginInstanceId.New()); var scope = new OwnedResourceScope();
        var lease = await pool.Register(peer, used).AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        await pool.CloseAsync(CancellationToken.None); await pool.CloseAsync(CancellationToken.None);
        Assert.Equal(1, unused.CloseCalls); Assert.Equal(1, used.CloseCalls); Assert.Empty(session.GetSnapshot().Connections);
        Assert.Equal(ConnectionUsePhase.Revoked, lease.GetSnapshot().Phase);
        Assert.Throws<InvalidOperationException>(() => pool.Register(peer, new FakeConnection()));
        await scope.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Cancelled_wait_keeps_close_owned_and_does_not_free_binding_early()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new FakeConnection(async () => { entered.TrySetResult(); await finish.Task; }); var pool = new ConnectionLeasePool(sessions);
        var owner = pool.Register(peer, wire); var scope = new OwnedResourceScope();
        var lease = await owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        using var cancelled = new CancellationTokenSource(); var release = lease.ReleaseAsync(cancelled.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancelled.Cancel();
        try { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release); Assert.Single(session.GetSnapshot().Connections); }
        finally { finish.TrySetResult(); }
        Assert.Equal(ConnectionUsePhase.Released, (await lease.ReleaseAsync(CancellationToken.None)).Phase);
        Assert.Equal(1, wire.CloseCalls); await scope.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Close_return_without_closed_state_is_quarantined()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var scope = new OwnedResourceScope(); var wire = new FakeConnection(confirmClosed: false);
        var lease = await new ConnectionLeasePool(sessions).Register(peer, wire).AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.ReleaseAsync(CancellationToken.None));
        Assert.Equal(ConnectionUsePhase.ReleaseFailed, lease.GetSnapshot().Phase); Assert.Single(session.GetSnapshot().Connections);
        await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(CancellationToken.None));
    }
    [Fact]
    public async Task Scope_stop_releases_only_its_usage_and_failed_registration_rolls_back()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local"));
        var session = sessions.Open(peer, PluginInstanceId.New()); var wire = new FakeConnection(); var owner = new ConnectionLeasePool(sessions).Register(peer, wire);
        var audio = new OwnedResourceScope(); var file = new OwnedResourceScope();
        await owner.AcquireAsync(audio, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        var other = await owner.AcquireAsync(file, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file"));
        await audio.StopAsync(CancellationToken.None); Assert.Equal(0, wire.CloseCalls); Assert.Equal(ConnectionUsePhase.Active, other.GetSnapshot().Phase);
        await file.StopAsync(CancellationToken.None); Assert.Equal(1, wire.CloseCalls);
        var stopped = new OwnedResourceScope(); await stopped.StopAsync(CancellationToken.None);
        var secondWire = new FakeConnection(); var secondOwner = new ConnectionLeasePool(sessions).Register(peer, secondWire);
        await Assert.ThrowsAsync<ResourceScopeStoppedException>(() => secondOwner.AcquireAsync(stopped, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio")));
        Assert.Equal(1, secondWire.CloseCalls); Assert.Empty(session.GetSnapshot().Connections);
    }
    [Fact]
    public async Task Later_close_failure_does_not_retroactively_fail_a_released_consumer()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var owner = new ConnectionLeasePool(sessions).Register(peer, new FakeConnection(() => Task.FromException(new IOException("synthetic failure"))));
        var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var first = await owner.AcquireAsync(a, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        var last = await owner.AcquireAsync(b, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file"));
        await first.ReleaseAsync(CancellationToken.None); await Assert.ThrowsAsync<IOException>(() => last.ReleaseAsync(CancellationToken.None));
        Assert.Equal(ConnectionUsePhase.Released, first.GetSnapshot().Phase); Assert.Null(first.GetSnapshot().CleanupFailure);
        Assert.Equal(ConnectionUsePhase.ReleaseFailed, last.GetSnapshot().Phase); Assert.NotNull(last.GetSnapshot().CleanupFailure);
        await a.StopAsync(CancellationToken.None); await Assert.ThrowsAsync<AggregateException>(() => b.StopAsync(CancellationToken.None));
    }
    [Fact]
    public async Task One_business_release_does_not_close_another_business_or_session_usage()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local"));
        var first = sessions.Open(peer, PluginInstanceId.New()); var second = sessions.Open(peer, PluginInstanceId.New());
        var wire = new FakeConnection(); var pool = new ConnectionLeasePool(sessions); var owner = pool.Register(peer, wire);
        var audioScope = new OwnedResourceScope(); var fileScope = new OwnedResourceScope();
        var audio = await owner.AcquireAsync(audioScope, first, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        var file = await owner.AcquireAsync(fileScope, second, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file"));
        await audio.ReleaseAsync(CancellationToken.None);
        Assert.Equal(0, wire.CloseCalls); Assert.Equal(ConnectionUsePhase.Active, file.GetSnapshot().Phase);
        first.RequestClose(); first.CompleteClose(); Assert.Single(second.GetSnapshot().Connections);
        await file.ReleaseAsync(CancellationToken.None); Assert.Equal(1, wire.CloseCalls); Assert.Empty(second.GetSnapshot().Connections);
        await audioScope.StopAsync(CancellationToken.None); await fileScope.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Last_release_waits_real_close_and_new_acquisition_cannot_reuse_closing_connection()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new FakeConnection(async () => { entered.TrySetResult(); await finish.Task; });
        var owner = new ConnectionLeasePool(sessions).Register(peer, wire);
        var scope = new OwnedResourceScope();
        var lease = await owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        var release = lease.ReleaseAsync(CancellationToken.None); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(release.IsCompleted); Assert.Single(session.GetSnapshot().Connections);
            await Assert.ThrowsAsync<InvalidOperationException>(() => owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file")));
        }
        finally { finish.TrySetResult(); }
        var result = await release; Assert.Equal(ConnectionUsePhase.Released, result.Phase); Assert.Empty(session.GetSnapshot().Connections);
        await scope.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Failed_close_is_quarantined_and_cannot_be_reported_as_release_success()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var wire = new FakeConnection(() => Task.FromException(new IOException("synthetic close failure")));
        var owner = new ConnectionLeasePool(sessions).Register(peer, wire);
        var scope = new OwnedResourceScope();
        var lease = await owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        await Assert.ThrowsAsync<IOException>(() => lease.ReleaseAsync(CancellationToken.None));
        Assert.Equal(ConnectionUsePhase.ReleaseFailed, lease.GetSnapshot().Phase);
        Assert.Single(session.GetSnapshot().Connections);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.AcquireAsync(scope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file")));
        await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(CancellationToken.None));
    }
    [Fact]
    public async Task Fault_revocation_retains_termination_reason_and_does_not_close_another_connection()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var session = sessions.Open(peer, PluginInstanceId.New());
        var pool = new ConnectionLeasePool(sessions); var one = new FakeConnection(); var two = new FakeConnection();
        var a = pool.Register(peer, one); var b = pool.Register(peer, two);
        var firstScope = new OwnedResourceScope(); var secondScope = new OwnedResourceScope();
        var first = await a.AcquireAsync(firstScope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("audio"));
        var second = await b.AcquireAsync(secondScope, session, PluginInstanceId.New(), Request(peer), CapabilityId.Parse("file"));
        await a.RevokeAsync(new(PluginFailureCode.Unavailable, "Synthetic external revocation"), CancellationToken.None);
        Assert.Equal(ConnectionUsePhase.Revoked, first.GetSnapshot().Phase); Assert.NotNull(first.GetSnapshot().Failure);
        Assert.Equal(ConnectionUsePhase.Revoked, (await first.ReleaseAsync(CancellationToken.None)).Phase);
        Assert.Equal(0, two.CloseCalls); Assert.Equal(ConnectionUsePhase.Active, second.GetSnapshot().Phase);
        await second.ReleaseAsync(CancellationToken.None);
        await firstScope.StopAsync(CancellationToken.None); await secondScope.StopAsync(CancellationToken.None);
    }
    private sealed class FakeConnection(Func<Task>? close = null, bool confirmClosed = true) : ITransportConnection
    {
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("test.transport"), TransportDeliveryMode.Message, 1024);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public int CloseCalls;
        public async Task CloseAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref CloseCalls); State = TransportConnectionState.Closing; if (close != null) await close(); if (confirmClosed) State = TransportConnectionState.Closed; }
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => throw new NotSupportedException("Lifecycle-only fixture");
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException("Lifecycle-only fixture");
    }
}
