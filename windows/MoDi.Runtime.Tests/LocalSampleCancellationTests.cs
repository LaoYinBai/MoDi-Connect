using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class LocalSampleCancellationTests
{
    [Fact]
    public async Task Sdk_local_sample_stops_when_work_is_cancelled_before_delegate_can_start()
    {
        var context = new Context(); var plugin = new MoDi.Samples.LocalPlugin(); await plugin.InitializeAsync(context, default);
        var instance = plugin.CreateInstance(context); await instance.StartAsync(default);
        await instance.StopAsync(default); Assert.Equal(BusinessInstanceState.Stopped, instance.Snapshot.State);
    }
    private sealed class Context : IPluginContext, IBusinessContext {
        public PluginId PluginId => PluginId.Parse("sample.local");
        public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public BusinessInstanceRequest Request { get; } = new(BusinessInstanceId.New(), BusinessScope.Local, ExecutionGeneration.From(1));
        public IServiceResolver Services => throw new NotSupportedException();
        public IResourceScope Resources { get; } = new PreCancelledScope();
    }
    private sealed class PreCancelledScope : IResourceScope {
        public IOwnedWork Run(Func<CancellationToken, Task> work) => new PreCancelledWork();
        public void Defer(Func<ValueTask> cleanup) { }
    }
    private sealed class PreCancelledWork : IOwnedWork {
        public Task Completion { get; } = Task.FromCanceled(new CancellationToken(true));
        public void RequestCancel() { }
    }
}
