using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class TransportRoleContractTests
{
    [Fact]
    public async Task A_wan_provider_can_discover_without_implementing_any_connect_method()
    {
        var discovery = new WanDiscovery();
        var candidates = await discovery.DiscoverAsync(CancellationToken.None);
        Assert.Equal("community.wan", discovery.Descriptor.Id.Value);
        Assert.Single(candidates);
        Assert.False(discovery is ITransportConnector);
        Assert.Equal("opaque-endpoint", candidates[0].Endpoint.Value);
    }

    [Fact]
    public void Business_channel_handle_has_no_connection_close_or_registry_mutation()
    {
        var methods = typeof(MoDi.App.Contracts.Channels.IChannelLease).GetMethods().Select(m => m.Name).ToArray();
        Assert.DoesNotContain("CloseAsync", methods);
        Assert.DoesNotContain("ConnectAsync", methods);
        Assert.DoesNotContain("Register", methods);
        Assert.Contains("ReleaseAsync", methods);
    }

    [Fact]
    public void Transport_send_completion_is_local_transfer_not_remote_acknowledgement()
    {
        var receipt = new TransportSendReceipt(13);
        Assert.Equal(13, receipt.BytesTransferred);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TransportSendReceipt(-1));
    }

    private class WanDiscovery : ITransport, ITransportDiscovery
    {
        public TransportProviderDescriptor Descriptor { get; } = new(TransportProviderId.Parse("community.wan"),
            TransportDeliveryMode.Message, 4096);
        public Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TransportObservation>>([new(
                MoDi.App.Contracts.Connectivity.TransportEndpoint.Parse("opaque-endpoint"), "Candidate")]);
    }
}
