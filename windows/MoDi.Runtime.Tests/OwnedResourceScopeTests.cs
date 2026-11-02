using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class OwnedResourceScopeTests
{
    [Fact]
    public async Task Invalidation_cancels_owned_work_without_claiming_effect_cleanup_completed()
    {
        var scope = new OwnedResourceScope();
        var cleaned = false;
        scope.Defer(() => { cleaned = true; return ValueTask.CompletedTask; });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = scope.Run(async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await scope.RequestStopAsync();
        Assert.Equal(ResourceScopeState.Stopping, scope.State);
        Assert.False(cleaned);
        Assert.Throws<ResourceScopeStoppedException>(() => scope.Run(_ => Task.CompletedTask));
        await scope.StopAsync(CancellationToken.None);
        Assert.True(work.Completion.IsCanceled);
        Assert.True(cleaned);
    }

    [Fact]
    public async Task Stop_is_joined_rejects_new_work_and_cleans_effects_in_reverse_order()
    {
        var scope = new OwnedResourceScope();
        var order = new List<int>();
        scope.Defer(() => { order.Add(1); return ValueTask.CompletedTask; });
        scope.Defer(() => { order.Add(2); return ValueTask.CompletedTask; });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = scope.Run(async token => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = scope.StopAsync(CancellationToken.None);
        Assert.Same(stop, scope.StopAsync(CancellationToken.None));
        await stop;
        Assert.Equal(ResourceScopeState.Stopped, scope.State);
        Assert.Equal([2, 1], order);
        Assert.True(work.Completion.IsCanceled);
        Assert.Throws<ResourceScopeStoppedException>(() => scope.Run(_ => Task.CompletedTask));
        Assert.Throws<ResourceScopeStoppedException>(() => scope.Defer(() => ValueTask.CompletedTask));
    }

    [Fact]
    public async Task Failed_cleanup_is_not_success_and_does_not_skip_other_owned_cleanup()
    {
        var scope = new OwnedResourceScope();
        var cleaned = false;
        scope.Defer(() => { cleaned = true; return ValueTask.CompletedTask; });
        scope.Defer(() => ValueTask.FromException(new IOException("injected cleanup failure")));
        await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(CancellationToken.None));
        Assert.True(cleaned);
        Assert.Equal(ResourceScopeState.Failed, scope.State);
        Assert.Equal(1, scope.PendingCleanupCount);
    }

    [Fact]
    public async Task Cancelling_a_waiter_does_not_abandon_cleanup_or_mark_it_complete()
    {
        var scope = new OwnedResourceScope();
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Run(_ => { entered.SetResult(); return complete.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var waitCancellation = new CancellationTokenSource();
        var wait = scope.StopAsync(waitCancellation.Token);
        waitCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(ResourceScopeState.Stopping, scope.State);
        complete.SetResult();
        await scope.StopAsync(CancellationToken.None);
        Assert.Equal(ResourceScopeState.Stopped, scope.State);
    }

    [Fact]
    public async Task A_stuck_owner_cannot_hold_another_owners_lifecycle_lock()
    {
        var first = new OwnedResourceScope();
        var second = new OwnedResourceScope();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Run(_ => { entered.SetResult(); return complete.Task; });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stuckStop = first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(stuckStop.IsCompleted);
        complete.SetResult();
        await stuckStop;
    }

    [Fact]
    public async Task Registered_background_failure_remains_observable()
    {
        var scope = new OwnedResourceScope();
        var work = scope.Run(_ => Task.FromException(new IOException("injected task failure")));
        await Assert.ThrowsAsync<IOException>(() => work.Completion);
        await scope.StopAsync(CancellationToken.None);
        Assert.Equal(ResourceScopeState.Stopped, scope.State);
        Assert.Single(scope.WorkFailures);
    }
}
