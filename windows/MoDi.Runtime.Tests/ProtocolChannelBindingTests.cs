using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Sessions;
using Xunit;
using SessionRegistry = MoDi.Sessions.SessionRegistry;

namespace MoDi.Runtime.Tests;

public sealed class ProtocolChannelBindingTests
{
    private static BusinessInstanceRequest Request(PeerId peer) => new(BusinessInstanceId.New(), BusinessScope.ForPeer(peer), ExecutionGeneration.From(1));
    [Fact]
    public async Task Audio_stop_releases_only_its_channel_binding_and_file_continues_on_same_authenticated_connection()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var wire = new ProtocolSessionOwnerTests.Wire();
        var protocol = new ProtocolSessionOwnerTests.Protocol(); var sessionScope = new OwnedResourceScope(); var a = new OwnedResourceScope(); var b = new OwnedResourceScope();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, wire), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, sessionScope, (_, _) => Task.CompletedTask, default);
        var audio = await session.OpenChannelAsync(PluginInstanceId.New(), Request(peer), ChannelId.Parse("audio/primary"), CapabilityId.Parse("test.audio"), ChannelFlowDirection.ReceiveOnly, a, default);
        var file = await session.OpenChannelAsync(PluginInstanceId.New(), Request(peer), ChannelId.Parse("file/primary"), CapabilityId.Parse("test.file"), ChannelFlowDirection.Duplex, b, default);
        Assert.Equal(2, sessions.GetSnapshot().Sessions.Single().Businesses.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => audio.SendAsync(new byte[] { 1 }, default)); Assert.Equal(0, protocol.Lease!.Channels[0].Sends);
        var messages = Assert.IsAssignableFrom<IChannelMessageLease>(audio);
        await using (var input = messages.ReceiveMessagesAsync(default).GetAsyncEnumerator())
        { Assert.True(await input.MoveNextAsync()); Assert.Equal(ChannelSequence.From(22, 16), input.Current.Sequence); }
        await a.StopAsync(default); Assert.Single(sessions.GetSnapshot().Sessions.Single().Businesses); Assert.Equal(0, wire.Closes);
        await file.SendAsync(new byte[] { 2 }, default); Assert.Equal(1, protocol.Lease.Channels[1].Sends);
        await Assert.ThrowsAnyAsync<Exception>(() => audio.SendAsync(new byte[] { 1 }, default));
        await b.StopAsync(default); Assert.Empty(sessions.GetSnapshot().Sessions.Single().Businesses); Assert.Equal(0, wire.Closes);
        await sessionScope.StopAsync(default); Assert.Equal(1, wire.Closes);
    }
    [Fact]
    public async Task Wrong_peer_scope_or_returned_channel_identity_never_grants_a_business_lease()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var protocol = new ProtocolSessionOwnerTests.Protocol();
        var root = new OwnedResourceScope(); var scope = new OwnedResourceScope();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, new ProtocolSessionOwnerTests.Wire()), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, root, (_, _) => Task.CompletedTask, default);
        await Assert.ThrowsAnyAsync<Exception>(() => session.OpenChannelAsync(PluginInstanceId.New(), Request(PeerId.Parse("wrong")), ChannelId.Parse("test/primary"), CapabilityId.Parse("test.use"), ChannelFlowDirection.Duplex, scope, default));
        Assert.Empty(protocol.Lease!.Channels); protocol.Lease.WrongChannel = true;
        await Assert.ThrowsAnyAsync<Exception>(() => session.OpenChannelAsync(PluginInstanceId.New(), Request(peer), ChannelId.Parse("test/primary"), CapabilityId.Parse("test.use"), ChannelFlowDirection.Duplex, scope, default));
        Assert.Empty(sessions.GetSnapshot().Sessions.Single().Businesses); Assert.Equal(0, protocol.Lease.Channels.Single().Releases);
        await scope.StopAsync(default); await root.StopAsync(default);
    }
    [Fact]
    public async Task Live_revocation_blocks_cached_channel_io_before_underlying_send()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var protocol = new ProtocolSessionOwnerTests.Protocol();
        var root = new OwnedResourceScope(); var scope = new OwnedResourceScope();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, new ProtocolSessionOwnerTests.Wire()), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, root, (_, _) => Task.CompletedTask, default);
        var lane = await session.OpenChannelAsync(PluginInstanceId.New(), Request(peer), ChannelId.Parse("test/primary"), CapabilityId.Parse("test.use"), ChannelFlowDirection.SendOnly, scope, default);
        protocol.Authority = false; await Assert.ThrowsAnyAsync<Exception>(() => lane.SendAsync(new byte[] { 1 }, default));
        Assert.Equal(0, protocol.Lease!.Channels[0].Sends); await scope.StopAsync(default); await root.StopAsync(default);
    }
    [Fact]
    public async Task Failed_channel_stop_retains_its_binding_and_prevents_false_clean_session_close()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var protocol = new ProtocolSessionOwnerTests.Protocol();
        var root = new OwnedResourceScope(); var scope = new OwnedResourceScope();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, new ProtocolSessionOwnerTests.Wire()), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, root, (_, _) => Task.CompletedTask, default);
        await session.OpenChannelAsync(PluginInstanceId.New(), Request(peer), ChannelId.Parse("test/primary"), CapabilityId.Parse("test.use"), ChannelFlowDirection.Duplex, scope, default);
        protocol.Lease!.Channels[0].FailRelease = true; await Assert.ThrowsAsync<AggregateException>(() => scope.StopAsync(default));
        Assert.Single(sessions.GetSnapshot().Sessions.Single().Businesses);
        await Assert.ThrowsAsync<AggregateException>(() => root.StopAsync(default)); Assert.Equal(ProtocolSessionPhase.Failed, session.GetSnapshot().Phase);
    }
    [Fact]
    public async Task Completed_old_generation_release_cannot_remove_replacement_binding()
    {
        var peer = PeerId.Parse("remote"); var sessions = new SessionRegistry(PeerId.Parse("local")); var protocol = new ProtocolSessionOwnerTests.Protocol();
        var root = new OwnedResourceScope(); var first = new OwnedResourceScope(); var second = new OwnedResourceScope();
        var session = await ProtocolSessionOwner.OpenAsync(sessions, new ConnectionLeasePool(sessions).Register(peer, new ProtocolSessionOwnerTests.Wire()), peer,
            PluginInstanceId.New(), PluginInstanceId.New(), protocol, root, (_, _) => Task.CompletedTask, default);
        var owner = PluginInstanceId.New(); var request = Request(peer); var channel = ChannelId.Parse("test/primary"); var purpose = CapabilityId.Parse("test.use");
        var prior = await session.OpenChannelAsync(owner, request, channel, purpose, ChannelFlowDirection.Duplex, first, default); await first.StopAsync(default);
        var replacement = request with { Generation = request.Generation.Next() };
        await session.OpenChannelAsync(owner, replacement, channel, purpose, ChannelFlowDirection.Duplex, second, default); await prior.ReleaseAsync(default);
        Assert.Equal(replacement.Generation, sessions.GetSnapshot().Sessions.Single().Businesses.Single().Generation);
        await second.StopAsync(default); await root.StopAsync(default);
    }
}
