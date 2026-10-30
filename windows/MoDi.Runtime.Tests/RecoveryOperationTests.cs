using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class RecoveryOperationTests
{
    [Fact]
    public async Task Owner_registry_deduplicates_scope_without_recreating_budget_and_rejects_after_close()
    {
        var registry = new RecoveryRegistry(); var target = Target(); var creations = 0; var attempts = 0;
        RecoveryOperation Create(RecoveryTarget scope) { creations++; return new(scope, () => true, _ => Task.FromResult(true), (_, _, _) => { attempts++; return Task.FromResult<ITransportConnection?>(null); }, _ => { }, TimeSpan.Zero); }
        var first = registry.GetOrCreate(target, Create); var observedAgain = registry.GetOrCreate(target with { }, Create);
        Assert.Same(first, observedAgain); await first.RunAsync(); await observedAgain.RunAsync(); Assert.Equal(1, creations); Assert.Equal(5, attempts);
        await registry.CloseAsync(); Assert.Throws<InvalidOperationException>(() => registry.GetOrCreate(target, Create));
    }
    [Fact]
    public async Task Candidate_from_another_provider_is_closed_instead_of_silently_switching_links()
    {
        var candidate = new Wire(); var target = Target() with { Provider = TransportProviderId.Parse("community.wan") };
        var recovery = new RecoveryOperation(target, () => true, _ => Task.FromResult(true), (actual, _, _) =>
        { Assert.Equal("community.wan", actual.Provider.Value); return Task.FromResult<ITransportConnection?>(candidate); }, _ => { }, TimeSpan.Zero);
        await Assert.ThrowsAsync<InvalidDataException>(() => recovery.RunAsync()); Assert.Equal(1, candidate.Closes);
        Assert.Equal(RecoveryPhase.Faulted, recovery.Snapshot.Phase); Assert.Equal(1, recovery.Snapshot.Attempts); await recovery.StopAsync();
    }
    [Fact]
    public async Task Stop_before_Run_does_not_create_any_attempt_or_notification()
    {
        var recovery = new RecoveryOperation(Target(), () => throw new Exception("Must not query"), _ => throw new Exception("Must not prepare"), (_, _, _) => throw new Exception("Must not connect"), _ => throw new Exception("Must not notify"));
        await recovery.StopAsync(); await recovery.RunAsync(); await recovery.StopAsync(); Assert.Equal(0, recovery.Snapshot.Attempts); Assert.Equal(RecoveryPhase.Cancelled, recovery.Snapshot.Phase);
    }
    [Fact]
    public async Task Throwing_cancellation_callback_does_not_abandon_the_attempt_or_its_late_resource()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ITransportConnection?>(TaskCreationOptions.RunContinuationsAsynchronously); var candidate = new Wire();
        var recovery = new RecoveryOperation(Target(), () => true, _ => Task.FromResult(true), async (_, _, token) =>
        {
            using var callback = token.Register(() => { cancelled.SetResult(); throw new IOException("Cancellation callback failed"); });
            entered.SetResult(); return await finish.Task;
        }, _ => { }, TimeSpan.Zero);
        var running = recovery.RunAsync(); await entered.Task; var stopping = recovery.StopAsync(); await cancelled.Task;
        try { await stopping.WaitAsync(TimeSpan.FromMilliseconds(100)); } catch (TimeoutException) { } catch (Exception) { }
        try { Assert.False(stopping.IsCompleted); } finally { finish.SetResult(candidate); }
        await Assert.ThrowsAsync<AggregateException>(() => stopping); await running;
        Assert.Equal(1, candidate.Closes);
    }
    private static RecoveryTarget Target() => new(PeerId.Parse("confirmed.peer"), SessionId.Parse(Guid.NewGuid().ToString("N")), BusinessInstanceId.New(), ExecutionGeneration.From(1), TransportProviderId.Parse("transport.lan"));
    [Fact]
    public async Task Exhaustion_is_five_and_repeated_Run_cannot_reset_budget_even_when_notification_fails()
    {
        var calls = 0; var notices = 0; var target = Target();
        var recovery = new RecoveryOperation(target, () => true, _ => Task.FromResult(true), (actual, number, _) =>
        { Assert.Equal(target, actual); Assert.Equal(++calls, number); return Task.FromResult<ITransportConnection?>(null); },
            _ => { notices++; throw new IOException("Notification unavailable"); }, TimeSpan.Zero);
        var run = recovery.RunAsync(); Assert.Same(run, recovery.RunAsync()); await run;
        Assert.Equal(5, calls); Assert.Equal(1, notices); Assert.Equal(RecoveryPhase.Exhausted, recovery.Snapshot.Phase);
        Assert.True(recovery.Snapshot.NotificationFailed); await recovery.RunAsync(); Assert.Equal(5, calls); await recovery.StopAsync();
    }
    [Fact]
    public async Task Cleanup_failure_is_not_an_attempt()
    {
        var calls = 0; var recovery = new RecoveryOperation(Target(), () => true, _ => Task.FromResult(false), (_, _, _) => { calls++; return Task.FromResult<ITransportConnection?>(null); }, _ => { }, TimeSpan.Zero);
        await recovery.RunAsync(); Assert.Equal(RecoveryPhase.CleanupBlocked, recovery.Snapshot.Phase); Assert.Equal(0, calls); Assert.Equal(0, recovery.Snapshot.Attempts); await recovery.StopAsync();
    }
    [Fact]
    public async Task Stop_waits_for_late_candidate_and_closes_it_without_publishing_success()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource<ITransportConnection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new Wire(); var recovery = new RecoveryOperation(Target(), () => true, _ => Task.FromResult(true), (_, _, _) => { entered.SetResult(); return finish.Task; }, _ => throw new Exception("Must not notify"), TimeSpan.Zero);
        var running = recovery.RunAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); var stopping = recovery.StopAsync();
        Assert.False(stopping.IsCompleted); finish.SetResult(candidate); await stopping.WaitAsync(TimeSpan.FromSeconds(3)); await running;
        Assert.Equal(1, candidate.Closes); Assert.Equal(RecoveryPhase.Cancelled, recovery.Snapshot.Phase); Assert.Null(recovery.TakeCandidate());
    }
    [Fact]
    public async Task Invalidated_intent_after_cleanup_prevents_connect()
    {
        var allowed = true; var calls = 0; var recovery = new RecoveryOperation(Target(), () => allowed, _ => { allowed = false; return Task.FromResult(true); }, (_, _, _) => { calls++; return Task.FromResult<ITransportConnection?>(null); }, _ => { }, TimeSpan.Zero);
        await recovery.RunAsync(); Assert.Equal(0, calls); Assert.Equal(RecoveryPhase.Cancelled, recovery.Snapshot.Phase); await recovery.StopAsync();
    }
    [Fact]
    public async Task Candidate_is_only_transport_available_and_has_a_single_ownership_transfer()
    {
        var candidate = new Wire(); var recovery = new RecoveryOperation(Target(), () => true, _ => Task.FromResult(true), (_, _, _) => Task.FromResult<ITransportConnection?>(candidate), _ => { }, TimeSpan.Zero);
        await recovery.RunAsync(); Assert.Equal(RecoveryPhase.TransportAvailable, recovery.Snapshot.Phase); Assert.Equal(1, recovery.Snapshot.Attempts);
        Assert.Same(candidate, recovery.TakeCandidate()); Assert.Null(recovery.TakeCandidate()); await recovery.StopAsync(); Assert.Equal(0, candidate.Closes); await candidate.CloseAsync(default);
    }
    private sealed class Wire : ITransportConnection
    {
        public int Closes;
        public ConnectionId Id { get; } = ConnectionId.New();
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("transport.lan"), TransportDeliveryMode.Message, 1200);
        public TransportConnectionState State { get; private set; } = TransportConnectionState.Connected;
        public Task CloseAsync(CancellationToken cancellationToken) { Closes++; State = TransportConnectionState.Closed; return Task.CompletedTask; }
        public Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken) => throw new NotSupportedException();
        public IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
