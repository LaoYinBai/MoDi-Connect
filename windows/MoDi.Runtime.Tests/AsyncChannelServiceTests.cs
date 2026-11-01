using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class AsyncChannelServiceTests
{
    [Fact]
    public async Task Public_sdk_acquires_real_bound_message_channel_through_async_scoped_factory()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var root = new OwnedResourceScope();
        var wire = new ProtocolSessionOwnerTests.Wire(); var protocol = new ProtocolSessionOwnerTests.Protocol();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, wire), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, root, (_, _) => Task.CompletedTask, default);
        var cap = CapabilityId.Parse("test.channel.message"); var registry = new ScopedServiceRegistry(); var provider = new OwnedResourceScope();
        var declaration = PluginDependencyGraphTests.Manifest("core.test-channels") with { ProvidedServices = [new(cap, "0.1.0")] };
        registry.BindPublisher(declaration, PluginInstanceId.New(), provider).PublishAsyncFactory<IChannelMessageLease>(cap, async (context, token) => {
            var request = context.Business ?? throw new InvalidOperationException("Business context required");
            var channel = await session.OpenChannelAsync(context.InstanceId, request, ChannelId.Parse("test/primary"), cap, ChannelFlowDirection.Duplex, context.Resources, token);
            return channel as IChannelMessageLease ?? throw new InvalidOperationException("Actual message capability required");
        });
        var consumer = PluginDependencyGraphTests.Manifest("community.sdk-consumer") with { ServiceDependencies = [new(cap, "^0.1.0")] };
        var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var requestA = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1));
        var requestB = requestA with { Id = BusinessInstanceId.New() };
        var one = await registry.BindConsumer(consumer, PluginInstanceId.New(), a, requestA).AcquireAsync<IChannelMessageLease>(cap, default);
        var two = await registry.BindConsumer(consumer, PluginInstanceId.New(), b, requestB).AcquireAsync<IChannelMessageLease>(cap, default);
        Assert.Equal(requestA.Id, one.Service.OwnerId); Assert.False(one.Service is IHostControl);
        await using (var input = one.Service.ReceiveMessagesAsync(default).GetAsyncEnumerator())
        { Assert.True(await input.MoveNextAsync()); Assert.Equal(ChannelSequence.From(22, 16), input.Current.Sequence); }
        var cached = one.Service; await one.DisposeAsync(); Assert.Throws<ServiceAccessException>(() => cached.OwnerId);
        Assert.Single(sessions.GetSnapshot().Sessions.Single().Businesses); await two.Service.SendAsync(new byte[] { 1 }, default);
        Assert.Equal(0, wire.Closes); await provider.StopAsync(default); Assert.Empty(sessions.GetSnapshot().Sessions.Single().Businesses);
        Assert.Throws<ServiceAccessException>(() => two.Service);
        await a.StopAsync(default); await b.StopAsync(default); Assert.Equal(0, a.PendingCleanupCount); Assert.Equal(0, b.PendingCleanupCount);
        await root.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
}
