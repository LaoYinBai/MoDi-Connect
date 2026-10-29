using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using SessionRegistry = MoDi.Sessions.SessionRegistry;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class SessionRegistryTests
{
    [Fact]
    public void Repeated_connection_replacement_does_not_accumulate_historical_connection_keys()
    {
        var session = new SessionRegistry(PeerId.Parse("local")).Open(PeerId.Parse("remote"), PluginInstanceId.New());
        for (var index = 0; index < 1024; index++)
        {
            var binding = session.BindConnection(PeerId.Parse("remote"), ConnectionId.New(), TransportProviderId.Parse("transport.lan"));
            session.UnbindConnection(binding);
        }
        Assert.Empty(session.GetSnapshot().Connections);
    }
    [Fact]
    public void Sessions_are_two_party_and_reject_third_peer_connection_binding()
    {
        var registry = new SessionRegistry(PeerId.Parse("local"));
        var session = registry.Open(PeerId.Parse("remote"), PluginInstanceId.New());
        var connection = ConnectionId.New(); var provider = TransportProviderId.Parse("community.wan");
        Assert.Throws<InvalidOperationException>(() => session.BindConnection(PeerId.Parse("third"), connection, provider));
        session.BindConnection(PeerId.Parse("remote"), connection, provider);
        Assert.Equal(PeerSessionPhase.TransportBound, session.GetSnapshot().Phase);
        Assert.Equal("remote", session.GetSnapshot().RemotePeer.Value);
        Assert.DoesNotContain("Ready", Enum.GetNames<PeerSessionPhase>());
    }
    [Fact]
    public void Two_sessions_to_different_peers_and_same_role_instances_remain_independent()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var caller = PluginInstanceId.New();
        var first = registry.Open(PeerId.Parse("a"), caller); var second = registry.Open(PeerId.Parse("b"), caller);
        var one = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(PeerId.Parse("a")), ExecutionGeneration.From(1));
        var two = one with { Id = BusinessInstanceId.New() }; var channel = ChannelId.Parse("audio/primary");
        first.AttachBusiness(caller, one, channel); first.AttachBusiness(caller, two, channel);
        first.DetachBusiness(caller, one.Id, one.Generation, channel);
        Assert.Single(first.GetSnapshot().Businesses); Assert.Empty(second.GetSnapshot().Businesses);
        Assert.Equal(2, registry.GetSnapshot().Sessions.Count);
    }
    [Fact]
    public void Old_generation_cannot_detach_new_binding_and_local_work_does_not_get_a_session()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var caller = PluginInstanceId.New();
        var session = registry.Open(PeerId.Parse("remote"), caller); var channel = ChannelId.Parse("data/primary");
        var first = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(PeerId.Parse("remote")), ExecutionGeneration.From(1));
        session.AttachBusiness(caller, first, channel); session.DetachBusiness(caller, first.Id, first.Generation, channel);
        var next = first with { Generation = first.Generation.Next() }; session.AttachBusiness(caller, next, channel);
        Assert.Throws<InvalidOperationException>(() => session.DetachBusiness(caller, first.Id, first.Generation, channel));
        Assert.Throws<InvalidOperationException>(() => session.AttachBusiness(caller, first with { Id = BusinessInstanceId.New(), Scope = BusinessScope.Local }, channel));
        Assert.Equal(next.Generation, Assert.Single(session.GetSnapshot().Businesses).Generation);
    }
    [Fact]
    public void Closing_is_not_closed_until_owned_bindings_are_released()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var session = registry.Open(PeerId.Parse("remote"), PluginInstanceId.New());
        var id = ConnectionId.New(); var binding = session.BindConnection(PeerId.Parse("remote"), id, TransportProviderId.Parse("transport.lan"));
        session.RequestClose(); Assert.Throws<InvalidOperationException>(session.CompleteClose);
        Assert.Equal(PeerSessionPhase.Closing, session.GetSnapshot().Phase);
        Assert.Throws<InvalidOperationException>(() => session.BindConnection(PeerId.Parse("remote"), ConnectionId.New(), TransportProviderId.Parse("transport.lan")));
        session.UnbindConnection(binding); session.CompleteClose();
        Assert.Equal(PeerSessionPhase.Closed, session.GetSnapshot().Phase);
        Assert.Empty(registry.GetSnapshot().Sessions);
    }
    [Fact]
    public void Released_business_generation_cannot_be_resurrected_by_late_attach()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var owner = PluginInstanceId.New();
        var session = registry.Open(PeerId.Parse("remote"), owner); var channel = ChannelId.Parse("audio/primary");
        var business = new BusinessInstanceRequest(BusinessInstanceId.New(), BusinessScope.ForPeer(PeerId.Parse("remote")), ExecutionGeneration.From(1));
        session.AttachBusiness(owner, business, channel); session.DetachBusiness(owner, business.Id, business.Generation, channel);
        Assert.Throws<InvalidOperationException>(() => session.AttachBusiness(owner, business, channel));
    }
    [Fact]
    public void Stale_connection_binding_cannot_unbind_a_new_usage_of_the_same_physical_connection()
    {
        var registry = new SessionRegistry(PeerId.Parse("local")); var session = registry.Open(PeerId.Parse("remote"), PluginInstanceId.New());
        var id = ConnectionId.New(); var provider = TransportProviderId.Parse("transport.lan");
        var first = session.BindConnection(PeerId.Parse("remote"), id, provider);
        session.UnbindConnection(first);
        var second = session.BindConnection(PeerId.Parse("remote"), id, provider);
        Assert.Throws<InvalidOperationException>(() => session.UnbindConnection(first));
        Assert.Single(session.GetSnapshot().Connections);
        session.UnbindConnection(second); session.RequestClose(); session.CompleteClose(); session.CompleteClose();
    }
}
