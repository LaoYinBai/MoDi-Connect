using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class SessionDirectoryPluginTests
{
    [Fact]
    public async Task Activity_updates_are_caller_scoped_and_do_not_run_callbacks_under_the_registry_lock()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var caller = PluginInstanceId.New(); var scope = new OwnedResourceScope();
        var view = registry.CreateUpdatesView(caller, scope); using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<SessionDirectorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        view.Subscribe(new Observer(snapshot => { if (Interlocked.Increment(ref calls) == 1) { entered.TrySetResult(); if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException(); } else if (snapshot.Sessions.Count > 0) latest.TrySetResult(snapshot); }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            registry.Open(PeerId.Parse("private"), PluginInstanceId.New());
            var own = registry.Open(PeerId.Parse("remote"), caller);
            own.BindConnection(PeerId.Parse("remote"), ConnectionId.New(), TransportProviderId.Parse("transport.lan"));
        }
        finally { resume.Set(); }
        var result = await latest.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal("remote", Assert.Single(result.Sessions).RemotePeer.Value);
        Assert.Equal(PeerSessionPhase.TransportBound, result.Sessions[0].Phase);
        await scope.StopAsync(CancellationToken.None); Assert.Equal(SessionSubscriptionState.Stopped, view.GetStatus().State);
    }
    private sealed class Observer(Action<SessionDirectorySnapshot> callback) : ISessionSnapshotObserver
    { public void OnSnapshot(SessionDirectorySnapshot snapshot) => callback(snapshot); }
    [Fact]
    public async Task Core_session_service_bootstraps_without_UI_and_reader_stop_cannot_close_sessions()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(registry);
        var plugin = new SessionDirectoryPlugin(registry, pool); var reader = new Reader();
        var manifest = PluginDependencyGraphTests.Manifest("community.activity") with { ServiceDependencies = [new(CapabilityId.Parse("session.directory"), "^0.1.0")] };
        var host = new PluginRuntimeHost([new(SessionDirectoryPlugin.Declaration, () => plugin)]);
        host.RegisterExternal(new(manifest, () => reader)); await host.InitializeAsync(); await host.ActivateExternalAsync(manifest.Id);
        Assert.True(host.CoreBootstrapSucceeded); Assert.Empty(reader.Directory!.GetSnapshot().Sessions);
        var mine = registry.Open(PeerId.Parse("remote"), reader.Id); registry.Open(PeerId.Parse("other"), PluginInstanceId.New());
        Assert.Equal(mine.GetSnapshot().Id, Assert.Single(reader.Directory.GetSnapshot().Sessions).Id);
        await host.DeactivateExternalAsync(manifest.Id, CancellationToken.None);
        Assert.Throws<ServiceAccessException>(() => reader.Directory.GetSnapshot()); Assert.Equal(2, registry.GetSnapshot().Sessions.Count);
        await host.ShutdownAsync(CancellationToken.None); Assert.Empty(registry.GetSnapshot().Sessions);
        Assert.Throws<InvalidOperationException>(() => registry.Open(PeerId.Parse("late"), PluginInstanceId.New()));
    }
    [Fact]
    public async Task Session_shutdown_retains_unreleased_business_and_cannot_claim_clean_close()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var plugin = new SessionDirectoryPlugin(registry, new ConnectionLeasePool(registry));
        var host = new PluginRuntimeHost([new(SessionDirectoryPlugin.Declaration, () => plugin)]); await host.InitializeAsync();
        var peer = PeerId.Parse("remote"); var owner = PluginInstanceId.New(); var session = registry.Open(peer, owner);
        var request = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1));
        session.AttachBusiness(owner, request, ChannelId.Parse("audio/primary"));
        await Assert.ThrowsAsync<AggregateException>(() => host.ShutdownAsync(CancellationToken.None));
        Assert.Equal(PeerSessionPhase.Closing, session.GetSnapshot().Phase); Assert.Single(session.GetSnapshot().Businesses);
        Assert.Equal(PluginRuntimeState.ReleaseFailed, Assert.Single(host.Snapshots).State);
    }
    private sealed class Reader : IPlugin
    {
        public PluginInstanceId Id; public ISessionDirectory? Directory;
        public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        { Id = context.InstanceId; Directory = (await context.Services.AcquireAsync<ISessionDirectory>(CapabilityId.Parse("session.directory"), cancellationToken)).Service; }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
