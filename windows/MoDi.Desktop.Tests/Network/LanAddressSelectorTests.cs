using System.Net;
using MoDi.Desktop.Network;
using Xunit;

namespace MoDi.Desktop.Tests.Network;

public sealed class LanAddressSelectorTests
{
    [Fact]
    public void Selects_the_default_route_address_instead_of_virtual_adapter_addresses()
    {
        var addresses = new[]
        {
            new LanAddressCandidate(IPAddress.Parse("172.27.64.1"), IsUsable: true, HasDefaultGateway: false),
            new LanAddressCandidate(IPAddress.Parse("192.168.56.1"), IsUsable: true, HasDefaultGateway: false),
            new LanAddressCandidate(IPAddress.Parse("172.20.182.22"), IsUsable: true, HasDefaultGateway: true),
        };

        var selected = LanAddressSelector.SelectAdvertisedAddresses(
            addresses,
            IPAddress.Parse("172.20.182.22"));

        Assert.Equal([IPAddress.Parse("172.20.182.22")], selected);
    }

    [Fact]
    public void Falls_back_to_usable_gateway_addresses_when_default_route_probe_is_unavailable()
    {
        var addresses = new[]
        {
            new LanAddressCandidate(IPAddress.Parse("172.27.64.1"), IsUsable: true, HasDefaultGateway: false),
            new LanAddressCandidate(IPAddress.Parse("10.0.0.25"), IsUsable: true, HasDefaultGateway: true),
            new LanAddressCandidate(IPAddress.Parse("169.254.10.20"), IsUsable: true, HasDefaultGateway: true),
        };

        var selected = LanAddressSelector.SelectAdvertisedAddresses(addresses, defaultRouteAddress: null);

        Assert.Equal([IPAddress.Parse("10.0.0.25")], selected);
    }

    [Fact]
    public void Excludes_prop_virtual_tunnel_and_benchmarking_route_in_favor_of_physical_lan_gateway()
    {
        Assert.False(LanAddressSelector.IsLanInterfaceType((System.Net.NetworkInformation.NetworkInterfaceType)53));
        Assert.True(LanAddressSelector.IsLanInterfaceType(System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211));
        Assert.True(LanAddressSelector.IsLanInterfaceType(System.Net.NetworkInformation.NetworkInterfaceType.Ethernet));

        var addresses = new[]
        {
            new LanAddressCandidate(IPAddress.Parse("198.18.0.1"), IsUsable: true, HasDefaultGateway: true),
            new LanAddressCandidate(IPAddress.Parse("192.168.56.1"), IsUsable: true, HasDefaultGateway: false),
            new LanAddressCandidate(IPAddress.Parse("192.168.31.90"), IsUsable: true, HasDefaultGateway: true),
        };

        var selected = LanAddressSelector.SelectAdvertisedAddresses(
            addresses,
            defaultRouteAddress: IPAddress.Parse("198.18.0.1"));

        Assert.Equal([IPAddress.Parse("192.168.31.90")], selected);
    }
}
