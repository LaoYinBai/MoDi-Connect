using MoDi.App.Contracts.Connectivity;
using Xunit;

namespace MoDi.Transports.Lan.Tests;

public sealed class LanServiceObservationsTests
{
    [Fact]
    public async Task Refresh_keeps_unexpired_metadata_and_expiry_does_not_invalidate_pending_resolution()
    {
        var now = DateTimeOffset.UnixEpoch;
        var observations = new LanServiceObservations(() => now); var epoch = observations.OpenEpoch();
        epoch.BeginLookup("one").Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1234"), "Phone", TimeSpan.FromSeconds(2));
        var refresh = epoch.BeginLookup("one");
        Assert.Single(await observations.DiscoverAsync(CancellationToken.None));
        now += TimeSpan.FromSeconds(3);
        Assert.Empty(await observations.DiscoverAsync(CancellationToken.None));
        Assert.True(refresh.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1235"), "Phone", TimeSpan.FromMinutes(1)));
        Assert.Equal("udp://127.0.0.1:1235", Assert.Single(await observations.DiscoverAsync(CancellationToken.None)).Endpoint.Value);
        epoch.Close();
    }
    [Fact]
    public async Task Delayed_resolution_cannot_resurrect_a_lost_service_or_a_stopped_epoch()
    {
        var observations = new LanServiceObservations(); var epoch = observations.OpenEpoch(); var old = epoch.BeginLookup("one"); epoch.Lost("one");
        Assert.False(old.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1234"), "Phone", TimeSpan.FromMinutes(1)));
        var next = epoch.BeginLookup("one"); epoch.Close(); var fresh = observations.OpenEpoch();
        Assert.False(next.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1234"), "Phone", TimeSpan.FromMinutes(1))); Assert.Empty(await observations.DiscoverAsync(CancellationToken.None)); fresh.Close();
    }
    [Fact]
    public async Task Same_name_services_stay_separate_and_older_lookup_cannot_replace_latest_endpoint()
    {
        var observations = new LanServiceObservations(); var epoch = observations.OpenEpoch();
        var old = epoch.BeginLookup("one"); var current = epoch.BeginLookup("one"); var other = epoch.BeginLookup("two");
        Assert.True(current.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1234"), "Phone", TimeSpan.FromMinutes(1)));
        Assert.True(other.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1235"), "Phone", TimeSpan.FromMinutes(1)));
        Assert.False(old.Resolve(TransportEndpoint.Parse("udp://127.0.0.1:9999"), "Phone", TimeSpan.FromMinutes(1)));
        Assert.Equal(2, (await observations.DiscoverAsync(CancellationToken.None)).Count); epoch.Close();
    }
    [Fact]
    public async Task Expired_service_is_removed_without_any_connection_attempt_and_epoch_budget_is_bounded()
    {
        var now = DateTimeOffset.UnixEpoch; var observations = new LanServiceObservations(() => now, 2); var epoch = observations.OpenEpoch();
        Assert.True(epoch.BeginLookup("one").Resolve(TransportEndpoint.Parse("udp://127.0.0.1:1234"), null, TimeSpan.FromSeconds(2)));
        epoch.BeginLookup("two"); Assert.Throws<InvalidOperationException>(() => epoch.BeginLookup("three"));
        now += TimeSpan.FromSeconds(3); Assert.Empty(await observations.DiscoverAsync(CancellationToken.None)); epoch.Close();
        var fresh = observations.OpenEpoch(); fresh.BeginLookup("three"); fresh.Close();
    }
}
