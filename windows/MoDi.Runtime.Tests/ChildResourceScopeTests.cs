using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public interface IForbiddenChildScopeBridge { IChildResourceScope Borrow(); }
public sealed class ChildResourceScopeTests
{
    [Fact]
    public async Task Child_release_does_not_stop_parent_or_sibling_and_parent_still_owns_remaining_child()
    {
        var parent = new OwnedResourceScope(); IResourceScope sdk = parent; var a = sdk.CreateChild(); var b = sdk.CreateChild(); var stopped = 0;
        a.Resources.Defer(() => { stopped++; return ValueTask.CompletedTask; }); b.Resources.Defer(() => { stopped++; return ValueTask.CompletedTask; });
        Assert.False(a.Resources is IChildResourceScope); await a.DisposeAsync(); Assert.Equal(1, stopped); Assert.Equal(ResourceScopeState.Active, parent.State);
        await b.Resources.Run(_ => Task.CompletedTask).Completion; Assert.Equal(1, parent.PendingCleanupCount);
        Assert.Throws<ResourceScopeStoppedException>(() => a.Resources.Defer(() => ValueTask.CompletedTask));
        await parent.StopAsync(default); Assert.Equal(2, stopped); Assert.Equal(0, parent.PendingCleanupCount);
    }
    [Fact]
    public async Task Repeated_sessions_reclaim_parent_slots_and_scope_depth_is_bounded()
    {
        var parent = new OwnedResourceScope(2);
        for (var i = 0; i < 64; i++) { var child = ((IResourceScope)parent).CreateChild(); await child.DisposeAsync(); }
        Assert.Equal(0, parent.PendingCleanupCount);
        IResourceScope leaf = parent;
        for (var i = 0; i < 32; i++) leaf = leaf.CreateChild().Resources;
        Assert.Throws<InvalidOperationException>(() => leaf.CreateChild()); await parent.StopAsync(default);
    }
    [Fact]
    public async Task Cancelled_wait_does_not_abandon_child_cleanup_or_pin_a_completed_parent_slot()
    {
        var parent = new OwnedResourceScope(); var child = ((IResourceScope)parent).CreateChild();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Resources.Defer(async () => { entered.SetResult(); await finish.Task; });
        var releasing = child.DisposeAsync().AsTask(); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancel = new CancellationTokenSource(); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => releasing.WaitAsync(cancel.Token));
        Assert.Equal(1, parent.PendingCleanupCount); finish.SetResult(); await releasing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, parent.PendingCleanupCount); await parent.StopAsync(default);
    }
    [Fact]
    public async Task Failed_child_cleanup_is_retained_without_blocking_an_independent_sibling()
    {
        var parent = new OwnedResourceScope(); var a = ((IResourceScope)parent).CreateChild(); var b = ((IResourceScope)parent).CreateChild();
        a.Resources.Defer(() => ValueTask.FromException(new IOException("Synthetic child cleanup failure")));
        await Assert.ThrowsAsync<AggregateException>(() => a.DisposeAsync().AsTask());
        await b.Resources.Run(_ => Task.CompletedTask).Completion; await b.DisposeAsync(); Assert.Equal(1, parent.PendingCleanupCount);
        await Assert.ThrowsAsync<AggregateException>(() => parent.StopAsync(default)); Assert.Equal(ResourceScopeState.Failed, parent.State);
        Assert.Throws<ResourceScopeStoppedException>(() => ((IResourceScope)parent).CreateChild());
    }
    [Fact]
    public async Task Child_work_failure_is_observed_locally_without_escalating_to_sibling_or_parent_work()
    {
        var parent = new OwnedResourceScope(); var a = ((IResourceScope)parent).CreateChild(); var b = ((IResourceScope)parent).CreateChild();
        var work = a.Resources.Run(_ => Task.FromException(new IOException("Synthetic child worker failure")));
        await Assert.ThrowsAsync<IOException>(() => work.Completion); await b.Resources.Run(_ => Task.CompletedTask).Completion;
        Assert.Empty(parent.WorkFailures); await a.DisposeAsync(); await b.DisposeAsync(); await parent.StopAsync(default);
    }
    [Fact]
    public async Task Resource_control_lease_cannot_be_leaked_through_an_ordinary_service_result()
    {
        var registry = new ScopedServiceRegistry(); var owner = new OwnedResourceScope(); var cap = CapabilityId.Parse("test.child.bridge");
        var manifest = PluginDependencyGraphTests.Manifest("test.child-provider") with { ProvidedServices = [new(cap, "0.1.0")] };
        var error = Assert.Throws<ServiceAccessException>(() => registry.BindPublisher(manifest, PluginInstanceId.New(), owner)
            .Publish<IForbiddenChildScopeBridge>(cap, _ => throw new Exception("Factory must not execute")));
        Assert.Equal(PluginFailureCode.Unauthorized, error.Code); await owner.StopAsync(default);
    }
}
