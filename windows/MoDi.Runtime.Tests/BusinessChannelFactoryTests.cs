using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Sessions;
using Xunit;

namespace MoDi.Runtime.Tests;
public sealed class BusinessChannelFactoryTests
{
    [Fact]
    public async Task Ordinary_sdk_business_opens_exact_session_and_stopping_one_factory_does_not_close_other_usage()
    {
        var peer = PeerId.Parse("remote"); var registry = new MoDi.Sessions.SessionRegistry(PeerId.Parse("local")); var pool = new ConnectionLeasePool(registry);
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var sessions = new SessionDirectoryPlugin(registry, pool, protocol, PluginInstanceId.New);
        PluginRuntimeHost host = null!;
        var channels = new BusinessChannelServicesPlugin(owner => host.IsCurrentPlugin(owner), (_, purpose, _) => purpose.Value == "test.data");
        var consumer = new Consumer(); var manifest = PluginDependencyGraphTests.Manifest("community.factory-consumer") with {
            ProvidedCapabilities = [CapabilityId.Parse("test.data")], ServiceDependencies = [new(BusinessChannelServicesPlugin.FactoryCapability, "^0.1.0")]
        };
        host = new([new(SessionDirectoryPlugin.Declaration, () => sessions), new(BusinessChannelServicesPlugin.Declaration, () => channels), new(manifest, () => consumer)]);
        await host.InitializeAsync(); var wire = new ProtocolSessionOwnerTests.Wire();
        var session = await sessions.OpenRegisteredConnectionAsync(pool.Register(peer, wire), peer, default);
        var owner = host.Snapshots.Single(item => item.Id == manifest.Id).InstanceId;
        var noReservation = host.CreateBusiness(manifest.Id, BusinessScope.ForPeer(peer));
        await Assert.ThrowsAsync<ServiceAccessException>(() => noReservation.StartAsync()); await noReservation.StopAsync(default);
        var a = host.CreateBusiness(manifest.Id, BusinessScope.ForPeer(peer)); var b = host.CreateBusiness(manifest.Id, BusinessScope.ForPeer(peer));
        using var bindA = channels.Bind(owner, Request(a), session); using var bindB = channels.Bind(owner, Request(b), session);
        await a.StartAsync(); await b.StartAsync();
        var laneA = consumer.Instances[a.Snapshot.Id].Lane!; var laneB = consumer.Instances[b.Snapshot.Id].Lane!;
        Assert.Equal(session.GetSnapshot().Binding.SessionId, laneA.SessionId); Assert.Equal(a.Snapshot.Id, laneA.OwnerId);
        await using (var input = laneA.ReceiveMessagesAsync(default).GetAsyncEnumerator()) { Assert.True(await input.MoveNextAsync()); Assert.NotNull(input.Current.Sequence); }
        await laneA.UpdateLocalPropertiesAsync(new([new("test.local", "value")]), default);
        Assert.Equal("value", protocol.Lease!.Channels.Single(item => item.OwnerId == a.Snapshot.Id).LocalProperties!.Values.Single().Value);
        await using (var properties = laneA.WatchPeerPropertiesAsync(default).GetAsyncEnumerator()) { Assert.True(await properties.MoveNextAsync()); Assert.Equal("test.peer", properties.Current.Values.Single().Name); }
        bindA.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => laneA.UpdateLocalPropertiesAsync(new([]), default));
        await Assert.ThrowsAnyAsync<Exception>(() => laneA.SendAsync(new byte[] { 1 }, default));
        await laneB.SendAsync(new byte[] { 1 }, default);
        await a.StopAsync(default); Assert.Equal(0, wire.Closes); await laneB.SendAsync(new byte[] { 1 }, default);
        await Assert.ThrowsAnyAsync<Exception>(() => laneA.SendAsync(new byte[] { 1 }, default));
        await b.StopAsync(default); Assert.Equal(0, wire.Closes); await host.ShutdownAsync(default); Assert.Equal(1, wire.Closes);
    }
    private static BusinessInstanceRequest Request(BusinessInstanceController controller) => new(controller.Snapshot.Id, controller.Snapshot.Scope, controller.Snapshot.Generation);
    private sealed class Consumer : IPlugin, IBusinessPlugin
    {
        internal readonly Dictionary<BusinessInstanceId, Instance> Instances = [];
        public Task InitializeAsync(IPluginContext context, CancellationToken token) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
        public IBusinessInstance CreateInstance(IBusinessContext context) { var instance = new Instance(context); Instances.Add(context.Request.Id, instance); return instance; }
    }
    private sealed class Instance(IBusinessContext context) : IBusinessInstance
    {
        private IServiceLease<IChannelFactory>? _factory;
        internal IChannelMessageLease? Lane;
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(context.Request.Id, context.Request.Scope, context.Request.Generation, BusinessInstanceState.Created);
        public async Task StartAsync(CancellationToken token) {
            _factory = await context.Services.AcquireAsync<IChannelFactory>(BusinessChannelServicesPlugin.FactoryCapability, token);
            Lane = await _factory.Service.OpenMessagesAsync(ChannelId.Parse("test/primary"), CapabilityId.Parse("test.data"), ChannelFlowDirection.Duplex, token);
            Snapshot = Snapshot with { State = BusinessInstanceState.Running };
        }
        public async Task StopAsync(CancellationToken token) { if (Lane != null) await Lane.ReleaseAsync(token); if (_factory != null) await _factory.DisposeAsync(); }
    }
}
