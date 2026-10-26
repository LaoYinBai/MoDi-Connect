using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class BusinessInstanceControllerTests
{
    [Fact]
    public async Task Owned_work_failure_stops_only_its_owner_and_cleaned_owner_can_be_explicitly_restarted()
    {
        var plugin = new TestPlugin { RegisterWork = true, FailWork = true,
            WorkFailureGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var controller = Controller(plugin);
        await controller.StartAsync();
        plugin.WorkFailureGate.SetResult();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (controller.Snapshot.State == BusinessInstanceState.Running && DateTime.UtcNow < until) await Task.Delay(1);
        Assert.NotEqual(BusinessInstanceState.Running, controller.Snapshot.State);
        await controller.StopAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Stopped, controller.Snapshot.State);
        Assert.NotNull(controller.Snapshot.Failure);
        plugin.FailWork = false;
        await controller.StartAsync();
        Assert.Equal(BusinessInstanceState.Running, controller.Snapshot.State);
        await controller.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Independent_instances_own_distinct_resources_and_stop_independently()
    {
        var plugin = new TestPlugin();
        var first = Controller(plugin);
        var second = Controller(plugin);
        await first.StartAsync();
        await second.StartAsync();
        Assert.NotSame(plugin.Created[0].Context.Resources, plugin.Created[1].Context.Resources);
        await first.StopAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Stopped, first.Snapshot.State);
        Assert.Equal(BusinessInstanceState.Running, second.Snapshot.State);
        Assert.Same(BusinessScope.Local, plugin.Created[0].Context.Request.Scope);
        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stop_failure_forbids_replacement_start()
    {
        var plugin = new TestPlugin { FailStop = true };
        var controller = Controller(plugin);
        await controller.StartAsync();
        await Assert.ThrowsAsync<AggregateException>(() => controller.StopAsync(CancellationToken.None));
        Assert.Equal(BusinessInstanceState.StopFailed, controller.Snapshot.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync());
        Assert.Single(plugin.Created);
    }

    [Fact]
    public async Task Stop_during_start_waits_for_actual_start_exit_and_late_plugin_state_cannot_revive_it()
    {
        var plugin = new TestPlugin { StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var controller = Controller(plugin);
        var start = controller.StartAsync();
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var stop = controller.StopAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Stopping, controller.Snapshot.State);
        Assert.False(stop.IsCompleted);
        plugin.StartGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        await stop;
        plugin.Created[0].ReportLateRunning();
        Assert.Equal(BusinessInstanceState.Stopped, controller.Snapshot.State);
    }

    [Fact]
    public async Task Restart_advances_generation_and_replaces_only_after_confirmed_stop()
    {
        var plugin = new TestPlugin();
        var controller = Controller(plugin);
        await controller.StartAsync();
        var original = controller.Snapshot.Generation;
        await controller.StopAsync(CancellationToken.None);
        await controller.StartAsync();
        Assert.Equal(original.Next(), controller.Snapshot.Generation);
        Assert.Equal(BusinessInstanceState.Stopped, plugin.Created[0].Snapshot.State);
        Assert.Equal(BusinessInstanceState.Running, plugin.Created[1].Snapshot.State);
        await controller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Duplicate_stop_waiters_do_not_repeat_plugin_stop()
    {
        var plugin = new TestPlugin();
        var controller = Controller(plugin);
        await controller.StartAsync();
        var stop = controller.StopAsync(CancellationToken.None);
        Assert.Same(stop, controller.StopAsync(CancellationToken.None));
        await stop;
        Assert.Equal(1, plugin.Created.Single().StopCalls);
    }

    [Fact]
    public async Task Runtime_cleans_registered_work_even_when_plugin_stop_forgets_to_do_it()
    {
        var plugin = new TestPlugin { RegisterWork = true };
        var first = Controller(plugin);
        var second = Controller(plugin);
        await first.StartAsync();
        await second.StartAsync();
        await first.StopAsync(CancellationToken.None);
        Assert.True(plugin.Created[0].OwnedWork!.Completion.IsCanceled);
        Assert.Equal(1, plugin.Created[0].CleanupCount);
        Assert.False(plugin.Created[1].OwnedWork!.Completion.IsCompleted);
        await second.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Returned_owner_identity_must_match_host_request()
    {
        var plugin = new TestPlugin { WrongOwner = true };
        var controller = Controller(plugin);
        await Assert.ThrowsAsync<InvalidDataException>(() => controller.StartAsync());
        Assert.Equal(BusinessInstanceState.StartFailed, controller.Snapshot.State);
        Assert.Equal(1, plugin.Created.Single().StopCalls);
        await controller.StopAsync(CancellationToken.None);
    }

    private static BusinessInstanceController Controller(TestPlugin plugin) => new(plugin, BusinessInstanceId.New(),
        BusinessScope.Local, (_, _) => new EmptyServices());

    private sealed class EmptyServices : IServiceResolver
    {
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class =>
            throw new NotSupportedException("This local fixture has no remote or global services");
    }

    private sealed class TestPlugin : IBusinessPlugin
    {
        public bool FailStop { get; init; }
        public bool RegisterWork { get; init; }
        public bool WrongOwner { get; init; }
        public bool FailWork { get; set; }
        public TaskCompletionSource? WorkFailureGate { get; init; }
        public TaskCompletionSource? StartGate { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<TestInstance> Created { get; } = [];
        public IBusinessInstance CreateInstance(IBusinessContext context)
        {
            var instance = new TestInstance(this, context);
            Created.Add(instance);
            return instance;
        }
    }

    private sealed class TestInstance(TestPlugin plugin, IBusinessContext context) : IBusinessInstance
    {
        public IBusinessContext Context => context;
        public int StopCalls { get; private set; }
        public int CleanupCount { get; private set; }
        public IOwnedWork? OwnedWork { get; private set; }
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(plugin.WrongOwner ? BusinessInstanceId.New() : context.Request.Id,
            context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            plugin.Entered.TrySetResult();
            if (plugin.StartGate != null) await plugin.StartGate.Task;
            else cancellationToken.ThrowIfCancellationRequested();
            if (plugin.RegisterWork)
            {
                OwnedWork = context.Resources.Run(async token =>
                {
                    if (plugin.WorkFailureGate != null) await plugin.WorkFailureGate.Task;
                    if (plugin.FailWork) throw new IOException("injected worker failure");
                    await Task.Delay(Timeout.Infinite, token);
                });
                context.Resources.Defer(() => { CleanupCount++; return ValueTask.CompletedTask; });
            }
            Snapshot = Snapshot with { State = BusinessInstanceState.Running };
        }
        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCalls++;
            if (plugin.FailStop) throw new IOException("injected Stop failure");
            Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            return Task.CompletedTask;
        }
        public void ReportLateRunning() => Snapshot = Snapshot with { State = BusinessInstanceState.Running };
    }
}
