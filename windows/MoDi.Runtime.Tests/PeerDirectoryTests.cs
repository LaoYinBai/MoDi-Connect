using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.Peers;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PeerDirectoryTests
{
    private static readonly TransportProviderId Lan = TransportProviderId.Parse("transport.lan");
    private static readonly TransportProviderId P2p = TransportProviderId.Parse("transport.p2p");
    [Fact]
    public void Invitation_confirmation_has_its_own_expiry_without_replacing_passive_discovery_or_trusting_peer()
    {
        var now = DateTimeOffset.UtcNow; var directory = new PeerDirectory(() => now); var caller = PluginInstanceId.New();
        using var source = directory.OpenSource(Lan); source.Observe("normal", 1, TransportEndpoint.Parse("udp://127.0.0.1:1"), "candidate");
        var target = directory.ConfirmInvitationTarget(caller, PeerId.Parse("invited"), new(Lan, TransportEndpoint.Parse("opaque:invited")), now.AddMinutes(1));
        var snapshot = directory.GetSnapshot(); Assert.Single(snapshot.Observations); Assert.Empty(snapshot.Peers); Assert.Equal(TargetAvailability.Available, Assert.Single(snapshot.Targets).Availability);
        now = now.AddMinutes(2); Assert.Equal(TargetAvailability.Unavailable, Assert.Single(directory.GetSnapshot().Targets).Availability);
        Assert.Throws<ServiceAccessException>(() => directory.ClearTarget(PluginInstanceId.New(), target)); directory.ClearTarget(caller, target); Assert.Empty(directory.GetSnapshot().Targets);
    }
    [Fact]
    public void Different_requesters_keep_independent_target_confirmations()
    {
        var directory = new PeerDirectory(); using var source = directory.OpenSource(Lan);
        source.Observe("one", 1, TransportEndpoint.Parse("opaque:a"), "One");
        source.Observe("two", 1, TransportEndpoint.Parse("opaque:b"), "Two");
        var observations = directory.GetSnapshot().Observations;
        var ownerA = PluginInstanceId.New(); var ownerB = PluginInstanceId.New();
        var first = directory.ConfirmTarget(ownerA, observations[0].Id);
        var second = directory.ConfirmTarget(ownerB, observations[1].Id);
        var snapshot = directory.GetSnapshot();
        Assert.Equal(2, snapshot.Targets.Count);
        Assert.Contains(snapshot.Targets, target => target.ConfirmationId == first);
        Assert.Contains(snapshot.Targets, target => target.ConfirmationId == second);
        Assert.Equal(first, Assert.Single(directory.CreateView(ownerA).GetSnapshot().Targets).ConfirmationId);
        Assert.Equal(second, Assert.Single(directory.CreateView(ownerB).GetSnapshot().Targets).ConfirmationId);
        Assert.Throws<ServiceAccessException>(() => directory.ClearTarget(ownerB, first));
        directory.ClearTarget(ownerA, first);
        Assert.Equal(second, Assert.Single(directory.GetSnapshot().Targets).ConfirmationId);
    }
    [Fact]
    public void Changed_identity_claim_invalidates_target_even_if_endpoint_did_not_change()
    {
        var directory = new PeerDirectory();
        using var source = directory.OpenSource(Lan);
        source.Observe("same-address", 1, TransportEndpoint.Parse("opaque:a"), "Phone", PeerId.Parse("first"));
        directory.ConfirmTarget(PluginInstanceId.New(), Assert.Single(directory.GetSnapshot().Observations).Id);
        source.Observe("same-address", 2, TransportEndpoint.Parse("opaque:a"), "Phone", PeerId.Parse("other"));
        Assert.Equal(TargetAvailability.Unavailable, directory.GetSnapshot().Targets.Single().Availability);
        Assert.Equal(PeerId.Parse("first"), directory.GetSnapshot().Targets.Single().ExpectedPeer);
    }
    [Fact]
    public async Task Actual_sdk_facade_is_read_only_and_bound_to_its_consumer_lease()
    {
        var directory = new PeerDirectory();
        var capability = CapabilityId.Parse("peer.directory");
        var registry = new ScopedServiceRegistry();
        var provider = PluginDependencyGraphTests.Manifest("core.peers") with { ProvidedServices = [new(capability, "0.1.0")] };
        var owner = new OwnedResourceScope(); var reader = new OwnedResourceScope();
        registry.BindPublisher(provider, PluginInstanceId.New(), owner).Publish<IPeerDirectory>(capability, context => directory.CreateView(context.InstanceId));
        var consumer = PluginDependencyGraphTests.Manifest("test.reader") with { ServiceDependencies = [new(capability, "^0.1.0")] };
        var lease = await registry.BindConsumer(consumer, PluginInstanceId.New(), reader).AcquireAsync<IPeerDirectory>(capability, CancellationToken.None);
        directory.RememberPeer(PeerId.Parse("known"), "Mine");
        var cached = lease.Service;
        Assert.False(cached is PeerDirectory); Assert.Single(cached.GetSnapshot().Peers);
        var snapshot = cached.GetSnapshot();
        Assert.Throws<NotSupportedException>(() => ((IList<KnownPeerSnapshot>)snapshot.Peers).Clear());
        await reader.StopAsync(CancellationToken.None);
        Assert.Throws<ServiceAccessException>(() => cached.GetSnapshot());
        Assert.Single(directory.GetSnapshot().Peers);
        await owner.StopAsync(CancellationToken.None);
    }
    [Fact]
    public void Same_name_and_claim_do_not_merge_observations_or_grant_trust()
    {
        var directory = new PeerDirectory();
        using var source = directory.OpenSource(Lan);
        var claim = PeerId.Parse("advertised-peer");
        source.Observe("one", 1, TransportEndpoint.Parse("opaque:a"), "Phone", claim);
        source.Observe("two", 1, TransportEndpoint.Parse("opaque:b"), "Phone", claim);
        var snapshot = directory.GetSnapshot();
        Assert.Equal(2, snapshot.Observations.Count);
        Assert.Empty(snapshot.Peers); Assert.Empty(snapshot.Targets);
    }
    [Fact]
    public void Stale_loss_or_source_cannot_erase_replacement_generation()
    {
        var directory = new PeerDirectory();
        using var first = directory.OpenSource(Lan);
        first.Observe("phone", 2, TransportEndpoint.Parse("opaque:new"), "Phone");
        first.Lost("phone", 1);
        Assert.Single(directory.GetSnapshot().Observations);
        using var second = directory.OpenSource(Lan);
        second.Observe("phone", 1, TransportEndpoint.Parse("opaque:replacement"), "Phone");
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Lost("phone", 9));
        Assert.Equal("opaque:replacement", Assert.Single(directory.GetSnapshot().Observations).Endpoint.Value);
    }
    [Fact]
    public void Lost_target_does_not_authorize_first_remaining_candidate_or_changed_endpoint()
    {
        var directory = new PeerDirectory();
        using var source = directory.OpenSource(Lan);
        source.Observe("a", 1, TransportEndpoint.Parse("opaque:a"), "Same");
        source.Observe("b", 1, TransportEndpoint.Parse("opaque:b"), "Same");
        var one = directory.GetSnapshot().Observations.Single(item => item.Endpoint.Value == "opaque:a");
        directory.ConfirmTarget(PluginInstanceId.New(), one.Id);
        source.Observe("a", 2, TransportEndpoint.Parse("opaque:changed"), "Same");
        Assert.Equal(TargetAvailability.Unavailable, directory.GetSnapshot().Targets.Single().Availability);
        Assert.Equal("opaque:a", directory.GetSnapshot().Targets.Single().Endpoint.Value);
        source.Lost("a", 3);
        Assert.Equal(TargetAvailability.Unavailable, directory.GetSnapshot().Targets.Single().Availability);
        Assert.Single(directory.GetSnapshot().Observations);
    }
    [Fact]
    public void Remembered_identity_and_revocation_are_not_replaced_by_discovery()
    {
        var directory = new PeerDirectory();
        var peer = PeerId.Parse("known-device");
        directory.RememberPeer(peer, "My phone"); directory.RevokePeer(peer);
        using var source = directory.OpenSource(P2p);
        source.Observe("nearby", 1, TransportEndpoint.Parse("p2p:somewhere"), "My phone", peer);
        var snapshot = directory.GetSnapshot();
        Assert.Equal(PeerTrustState.Revoked, Assert.Single(snapshot.Peers).Trust);
        Assert.Equal("My phone", snapshot.Peers[0].Alias);
        Assert.Single(snapshot.Observations); Assert.Empty(snapshot.Targets);
    }
    [Fact]
    public void Late_observation_cannot_resurrect_a_removed_candidate()
    {
        var directory = new PeerDirectory();
        using var source = directory.OpenSource(Lan);
        source.Observe("phone", 1, TransportEndpoint.Parse("opaque:a"), "Phone");
        source.Lost("phone", 3);
        source.Observe("phone", 2, TransportEndpoint.Parse("opaque:late"), "Phone");
        Assert.Empty(directory.GetSnapshot().Observations);
    }
    [Fact]
    public void Expiration_advances_snapshot_revision_without_removing_remembered_identity()
    {
        var now = DateTimeOffset.UtcNow;
        var directory = new PeerDirectory(() => now);
        directory.RememberPeer(PeerId.Parse("offline"), "Retained");
        using var source = directory.OpenSource(Lan);
        source.Observe("phone", 1, TransportEndpoint.Parse("opaque:a"), "Phone", ttl: TimeSpan.FromSeconds(1));
        var before = directory.GetSnapshot().Revision; now += TimeSpan.FromSeconds(2);
        var after = directory.GetSnapshot();
        Assert.Empty(after.Observations); Assert.Single(after.Peers); Assert.True(after.Revision > before);
    }
}
