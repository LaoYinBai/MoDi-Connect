using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.State;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class DurableRecoveryOperationTests
{
    [Fact]
    public async Task Five_failed_authenticated_restorations_exhaust_durable_budget_and_notify_once()
    {
        using var fixture = new Fixture(); var attempts = 0; var notifications = 0;
        var operation = new DurableRecoveryOperation(fixture.State, "client.audio", () => true, _ => Task.CompletedTask,
            _ => { attempts++; return Task.FromResult(false); }, () => notifications++, TimeSpan.Zero);
        await Task.WhenAll(operation.RunAsync(), operation.RunAsync()); await operation.RunAsync();
        Assert.Equal(5, attempts); Assert.Equal(1, notifications);
        Assert.Equal(RecoveryPhase.Exhausted, Assert.Single(fixture.State.GetSnapshot().Recoveries).Phase);
        await operation.StopAsync();
    }
    [Fact]
    public async Task Stop_is_durable_before_waiting_for_late_attempt_and_late_success_cannot_restart()
    {
        using var fixture = new Fixture(); var entered = new TaskCompletionSource(); var returned = new TaskCompletionSource(); var attempts = 0;
        var operation = new DurableRecoveryOperation(fixture.State, "client.audio", () => true, _ => Task.CompletedTask,
            async _ => { attempts++; entered.SetResult(); await returned.Task; return true; }, () => throw new Exception("No notification after Stop"), TimeSpan.Zero);
        var running = operation.RunAsync(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stopped = operation.StopAsync();
        Assert.Equal(RecoveryPhase.Stopped, Assert.Single(fixture.State.GetSnapshot().Recoveries).Phase); Assert.False(stopped.IsCompleted);
        returned.SetResult(); await stopped.WaitAsync(TimeSpan.FromSeconds(3)); await running; await operation.RunAsync();
        Assert.Equal(1, attempts); Assert.Equal(RecoveryPhase.Stopped, Assert.Single(fixture.State.GetSnapshot().Recoveries).Phase);
    }
    [Fact]
    public async Task Failed_cleanup_blocks_attempts_and_manual_budget_reset()
    {
        using var fixture = new Fixture(); var attempts = 0;
        var operation = new DurableRecoveryOperation(fixture.State, "client.audio", () => true, _ => Task.FromException(new IOException("cleanup")),
            _ => { attempts++; return Task.FromResult(false); }, () => { }, TimeSpan.Zero);
        await Assert.ThrowsAnyAsync<Exception>(() => operation.RunAsync()); Assert.Equal(0, attempts);
        Assert.Equal(RecoveryPhase.CleanupBlocked, Assert.Single(fixture.State.GetSnapshot().Recoveries).Phase);
        Assert.Throws<InvalidOperationException>(() => fixture.State.BeginManualRecovery("client.audio", PeerId.Parse("remote"), TransportProviderId.Parse("test.wan")));
        await Assert.ThrowsAnyAsync<Exception>(() => operation.StopAsync());
    }
    [Fact]
    public async Task Only_successful_live_result_can_renew_an_outage_and_old_episode_stop_cannot_stop_its_successor()
    {
        using var fixture = new Fixture(); var attempts = 0;
        var first = new DurableRecoveryOperation(fixture.State, "client.audio", () => true, _ => Task.CompletedTask, _ => { attempts++; return Task.FromResult(true); }, () => { }, TimeSpan.Zero);
        Assert.True(await first.RunAsync()); var next = first.ContinueAfterSuccess();
        Assert.Throws<InvalidOperationException>(() => first.ContinueAfterSuccess());
        await first.StopAsync(); Assert.Equal(RecoveryPhase.Allowed, fixture.State.GetSnapshot().Recoveries.Single().Phase);
        Assert.True(await next.RunAsync()); Assert.Equal(2, attempts); await next.StopAsync();
    }
    [Fact]
    public async Task Late_stop_of_an_old_episode_cannot_overwrite_a_new_manual_cycle()
    {
        using var fixture = new Fixture();
        var old = new DurableRecoveryOperation(fixture.State, "client.audio", () => true, _ => Task.CompletedTask, _ => Task.FromResult(true), () => { }, TimeSpan.Zero);
        Assert.True(await old.RunAsync());
        var next = fixture.State.BeginManualRecovery("client.audio", PeerId.Parse("remote"), TransportProviderId.Parse("test.wan"));
        await old.StopAsync();
        var state = fixture.State.GetSnapshot().Recoveries.Single();
        Assert.Equal(next, state.Cycle); Assert.Equal(RecoveryPhase.Allowed, state.Phase);
    }
    [Fact]
    public async Task Losing_authority_during_cleanup_never_spends_a_retry_or_connects()
    {
        using var fixture = new Fixture();
        bool authorized = true;
        int restores = 0;
        var episode = new DurableRecoveryOperation(fixture.State, "client.audio", () => authorized,
            _ => { authorized = false; return Task.CompletedTask; },
            _ => { restores++; return Task.FromResult(true); }, () => throw new Exception("No exhaustion"), TimeSpan.Zero);
        Assert.False(await episode.RunAsync());
        var record = Assert.Single(fixture.State.GetSnapshot().Recoveries);
        Assert.Equal(RecoveryPhase.Stopped, record.Phase);
        Assert.Equal(0, record.Attempts);
        Assert.Equal(0, restores);
        await episode.StopAsync();
    }
    private sealed class Fixture : IDisposable {
        private readonly string path = Path.Combine(Path.GetTempPath(), "nextcore-recovery-" + Guid.NewGuid().ToString("N"));
        internal readonly NextCoreStateStore State;
        internal Fixture() { Directory.CreateDirectory(path); State = NextCoreStateStore.Open(path); State.Remember(PeerId.Parse("remote"), null); State.BeginManualRecovery("client.audio", PeerId.Parse("remote"), TransportProviderId.Parse("test.wan")); }
        public void Dispose() { State.Dispose(); Directory.Delete(path, true); }
    }
}
