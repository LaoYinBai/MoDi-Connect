using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class PluginLifecycleContractTests
{
    [Fact]
    public async Task One_loaded_plugin_can_create_independent_local_and_peer_instances()
    {
        var plugin = new LocalBusinessPlugin();
        await plugin.InitializeAsync(new TestContext(), CancellationToken.None);
        var first = plugin.CreateInstance(new TestBusinessContext(new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1))));
        var second = plugin.CreateInstance(new TestBusinessContext(new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1))));
        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        await first.StopAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Stopped, first.Snapshot.State);
        Assert.Equal(BusinessInstanceState.Running, second.Snapshot.State);
        Assert.NotEqual(first.Snapshot.Id, second.Snapshot.Id);
        await second.StopAsync(CancellationToken.None);
        await plugin.ReleaseAsync(CancellationToken.None);
    }

    [Fact]
    public void Generation_is_positive_and_cannot_wrap_or_match_a_different_instance()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ExecutionGeneration.From(0));
        Assert.Equal(2, ExecutionGeneration.From(1).Next().Value);
        Assert.Throws<OverflowException>(() => ExecutionGeneration.From(long.MaxValue).Next());
        Assert.NotEqual(BusinessInstanceId.New(), BusinessInstanceId.New());
        Assert.NotEqual(ConnectionId.New(), ConnectionId.New());
    }

    [Fact]
    public void Failure_snapshot_does_not_imply_cleanup_completed()
    {
        var snapshot = new BusinessInstanceSnapshot(BusinessInstanceId.New(),
            BusinessScope.Local, ExecutionGeneration.From(1), BusinessInstanceState.StopFailed,
            new PluginFailure(PluginFailureCode.CleanupIncomplete, "own cleanup has not converged"));
        Assert.NotEqual(BusinessInstanceState.Stopped, snapshot.State);
        Assert.Equal(PluginFailureCode.CleanupIncomplete, snapshot.Failure!.Code);
    }

    private sealed class LocalBusinessPlugin : IPlugin, IBusinessPlugin
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) => new LocalInstance(context.Request);
    }

    private sealed class LocalInstance(BusinessInstanceRequest request) : IBusinessInstance
    {
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(
            request.Id, request.Scope, request.Generation,
            BusinessInstanceState.Created);
        public Task StartAsync(CancellationToken cancellationToken)
        {
            Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken)
        {
            Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
            return Task.CompletedTask;
        }
    }

    private sealed class TestContext : IPluginContext, IServiceResolver
    {
        public PluginId PluginId => PluginId.Parse("community.local");
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => this;
        public IResourceScope Resources => throw new NotSupportedException("No load work in this contract fixture");
        public Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken)
            where T : class => throw new NotSupportedException("This local consumer requires no services.");
    }
    private sealed class TestBusinessContext(BusinessInstanceRequest request) : IBusinessContext
    {
        public BusinessInstanceRequest Request => request;
        public IResourceScope Resources => throw new NotSupportedException("This contract fixture does not start background work");
        public IServiceResolver Services => throw new NotSupportedException("This local fixture requires no services");
    }
}
