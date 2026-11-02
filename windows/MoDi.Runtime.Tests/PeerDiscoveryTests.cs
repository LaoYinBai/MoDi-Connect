using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Peers;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class PeerDiscoveryTests
{
    [Fact]
    public async Task Slow_provider_cannot_block_other_passive_source_and_removal_never_grants_trust_or_connects()
    {
        var directory = new PeerDirectory(); var slow = TransportProviderId.Parse("community.slow"); var fast = TransportProviderId.Parse("community.fast"); var active = true;
        var observation = new TransportObservation(TransportEndpoint.Parse("opaque:remote"), "untrusted candidate");
        var plugin = new PeerDiscoveryPlugin(directory, () => active ? [new(slow, TransportDeliveryMode.Message, 1024), new(fast, TransportDeliveryMode.Message, 1024)] : [],
            async (id, token) => { if (id == slow) await Task.Delay(Timeout.Infinite, token); return new[] { observation }; }, TimeSpan.FromMilliseconds(10));
        var host = new PluginRuntimeHost([new(PeerDirectoryPlugin.Declaration, () => new PeerDirectoryPlugin(directory)),
            new(TransportRuntime.Declaration, () => new Stub()), new(PeerDiscoveryPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync(); using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (directory.GetSnapshot().Observations.Count == 0) await Task.Delay(1, deadline.Token);
        Assert.Equal(fast, Assert.Single(directory.GetSnapshot().Observations).Provider); Assert.Empty(directory.GetSnapshot().Peers); Assert.Empty(directory.GetSnapshot().Targets);
        active = false; while (directory.GetSnapshot().Observations.Count != 0) await Task.Delay(1, deadline.Token);
        await host.ShutdownAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
    }
    [Fact]
    public async Task Rejected_registration_during_owner_invalidation_closes_source_without_false_cleanup_failure()
    {
        var directory = new PeerDirectory(); var resources = new StoppingResources(); var id = TransportProviderId.Parse("community.test");
        var plugin = new PeerDiscoveryPlugin(directory, () => [new(id, TransportDeliveryMode.Message, 1024)], (_, _) => throw new InvalidOperationException("Must not discover"));
        await plugin.InitializeAsync(new Context(resources), default); await resources.Work!.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(resources.Parent.WorkFailures); Assert.Empty(directory.GetSnapshot().Observations);
        await plugin.ReleaseAsync(default); await resources.Parent.StopAsync(default);
    }
    private sealed class StoppingResources : IChildResourceScopeFactory
    {
        internal OwnedResourceScope Parent = new(); internal IOwnedWork? Work;
        public IOwnedWork Run(Func<CancellationToken, Task> work) => Work = Parent.Run(work);
        public void Defer(Func<ValueTask> cleanup) => Parent.Defer(cleanup);
        public IChildResourceScope CreateChild() => throw new ResourceScopeStoppedException();
    }
    private sealed class Context(IResourceScope resources) : IPluginContext
    {
        public PluginId PluginId => PeerDiscoveryPlugin.Declaration.Id; public PluginInstanceId InstanceId { get; } = PluginInstanceId.New();
        public IServiceResolver Services => throw new InvalidOperationException("No service lookup expected"); public IResourceScope Resources => resources;
    }
    private sealed class Stub : IPlugin { public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask; public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask; }
}
