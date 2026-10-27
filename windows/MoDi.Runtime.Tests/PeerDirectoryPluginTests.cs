using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.Peers;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PeerDirectoryPluginTests
{
    [Fact]
    public async Task Commands_only_clear_their_own_confirmation_set_and_lease_release_cleans_it()
    {
        var directory = new PeerDirectory(); var registry = new ScopedServiceRegistry();
        var owner = new OwnedResourceScope(); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var cap = CapabilityId.Parse("peer.targets"); var caller = PluginInstanceId.New();
        registry.BindPublisher(PeerDirectoryPlugin.Declaration, PluginInstanceId.New(), owner).Publish<IPeerTargetCommands>(cap,
            context => directory.CreateCommandsView(context.InstanceId, ((IServiceBindingContext)context).Resources));
        var consumer = PluginDependencyGraphTests.Manifest("test.commands") with { ServiceDependencies = [new(cap, "^0.1.0")] };
        var first = await registry.BindConsumer(consumer, caller, a).AcquireAsync<IPeerTargetCommands>(cap, CancellationToken.None);
        var second = await registry.BindConsumer(consumer, caller, b).AcquireAsync<IPeerTargetCommands>(cap, CancellationToken.None);
        using var source = directory.OpenSource(TransportProviderId.Parse("transport.lan"));
        source.Observe("one", 1, TransportEndpoint.Parse("opaque:a"), "Phone");
        var observation = Assert.Single(directory.GetSnapshot().Observations);
        first.Service.ConfirmTarget(observation.Id); var other = second.Service.ConfirmTarget(observation.Id);
        Assert.Equal(2, directory.GetSnapshot().Targets.Count);
        Assert.Throws<ServiceAccessException>(() => first.Service.ClearTarget(other));
        await first.DisposeAsync(); Assert.Equal(other, Assert.Single(directory.GetSnapshot().Targets).ConfirmationId);
        await second.DisposeAsync(); Assert.Empty(directory.GetSnapshot().Targets); Assert.Empty(directory.GetSnapshot().Peers);
        await a.StopAsync(CancellationToken.None); await b.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Core_peer_plugin_bootstraps_without_UI_and_shutdown_revokes_sources_and_watchers()
    {
        var directory = new PeerDirectory(); var plugin = new PeerDirectoryPlugin(directory);
        var host = new PluginRuntimeHost([new(PeerDirectoryPlugin.Declaration, () => plugin)]);
        await host.InitializeAsync(); Assert.True(host.CoreBootstrapSucceeded);
        using var source = directory.OpenSource(TransportProviderId.Parse("transport.lan"));
        source.Observe("one", 1, TransportEndpoint.Parse("opaque:a"), "Phone");
        await host.ShutdownAsync(CancellationToken.None);
        Assert.Throws<ObjectDisposedException>(() => source.Observe("late", 2, TransportEndpoint.Parse("opaque:b"), "Late"));
        Assert.Throws<ObjectDisposedException>(() => directory.OpenSource(TransportProviderId.Parse("transport.lan")));
    }
    [Fact]
    public async Task Slow_observer_does_not_block_producer_or_other_observer_and_release_waits_real_callback()
    {
        var directory = new PeerDirectory(); var registry = new ScopedServiceRegistry();
        var provider = new OwnedResourceScope(); var slowOwner = new OwnedResourceScope(); var fastOwner = new OwnedResourceScope();
        var cap = CapabilityId.Parse("peer.updates");
        var manifest = PeerDirectoryPlugin.Declaration;
        registry.BindPublisher(manifest, PluginInstanceId.New(), provider).Publish<IPeerUpdates>(cap, context =>
            directory.CreateUpdatesView(context.InstanceId, ((IServiceBindingContext)context).Resources));
        var consumer = PluginDependencyGraphTests.Manifest("test.observer") with { ServiceDependencies = [new(cap, "^0.1.0")] };
        var slow = await registry.BindConsumer(consumer, PluginInstanceId.New(), slowOwner).AcquireAsync<IPeerUpdates>(cap, CancellationToken.None);
        var fast = await registry.BindConsumer(consumer, PluginInstanceId.New(), fastOwner).AcquireAsync<IPeerUpdates>(cap, CancellationToken.None);
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        var latest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.Service.Subscribe(new Observer(_ => { entered.Set(); if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test did not resume"); }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        fast.Service.Subscribe(new Observer(snapshot => { if (snapshot.Observations.Any(item => item.AdvertisedName == "Latest")) latest.TrySetResult(); }));
        using var source = directory.OpenSource(TransportProviderId.Parse("transport.lan"));
        for (var version = 1; version <= 12; version++) source.Observe("one", version, TransportEndpoint.Parse("opaque:a"), version == 12 ? "Latest" : "Intermediate");
        await latest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var release = slow.DisposeAsync().AsTask();
        try { Assert.False(release.IsCompleted); } finally { resume.Set(); }
        await release; Assert.Equal(PeerSubscriptionState.Active, fast.Service.GetStatus().State);
        await fast.DisposeAsync(); await slowOwner.StopAsync(CancellationToken.None); await fastOwner.StopAsync(CancellationToken.None);
        await provider.StopAsync(CancellationToken.None);
    }
    private sealed class Observer(Action<PeerDirectorySnapshot> receive) : IPeerSnapshotObserver
    { public void OnSnapshot(PeerDirectorySnapshot snapshot) => receive(snapshot); }
    [Fact]
    public async Task Observer_failure_is_queryable_and_does_not_fault_the_peer_provider()
    {
        var directory = new PeerDirectory(); var registry = new ScopedServiceRegistry();
        var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        var cap = CapabilityId.Parse("peer.updates");
        registry.BindPublisher(PeerDirectoryPlugin.Declaration, PluginInstanceId.New(), owner).Publish<IPeerUpdates>(cap, context =>
            directory.CreateUpdatesView(context.InstanceId, ((IServiceBindingContext)context).Resources));
        var consumer = PluginDependencyGraphTests.Manifest("test.bad-observer") with { ServiceDependencies = [new(cap, "^0.1.0")] };
        var lease = await registry.BindConsumer(consumer, PluginInstanceId.New(), reader).AcquireAsync<IPeerUpdates>(cap, CancellationToken.None);
        lease.Service.Subscribe(new Observer(_ => throw new InvalidOperationException("synthetic observer failure")));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (lease.Service.GetStatus().State != PeerSubscriptionState.Failed && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(PeerSubscriptionState.Failed, lease.Service.GetStatus().State);
        await lease.DisposeAsync();
        Assert.Single(reader.WorkFailures); Assert.Empty(owner.WorkFailures);
        using var source = directory.OpenSource(TransportProviderId.Parse("transport.lan"));
        source.Observe("healthy", 1, TransportEndpoint.Parse("opaque:a"), "Still works"); Assert.Single(directory.GetSnapshot().Observations);
        await reader.StopAsync(CancellationToken.None); await owner.StopAsync(CancellationToken.None);
    }
}
