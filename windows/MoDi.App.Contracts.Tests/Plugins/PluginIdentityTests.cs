using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class PluginIdentityTests
{
    [Theory]
    [InlineData("community.echo")]
    [InlineData("third-party.wan-v2")]
    [InlineData("zigbee")]
    public void Canonical_id_is_stable_and_independent_of_a_repository(string value)
    {
        Assert.Equal(value, PluginId.Parse(value).Value);
        Assert.Equal(PluginId.Parse(value), PluginId.Parse(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ../audio")]
    [InlineData("../audio")]
    [InlineData("https://github.com/owner/repo")]
    [InlineData("Display Name")]
    [InlineData("Community.Echo")]
    [InlineData("community..echo")]
    public void Noncanonical_identity_is_rejected_without_silent_normalization(string value)
    {
        Assert.False(PluginId.TryParse(value, out _));
        Assert.Throws<FormatException>(() => PluginId.Parse(value));
    }

    [Fact]
    public void New_provider_and_capability_are_not_limited_to_built_in_enums()
    {
        Assert.Equal("community.wan", TransportProviderId.Parse("community.wan").Value);
        Assert.Equal("community.sensor.read", CapabilityId.Parse("community.sensor.read").Value);
    }

    [Fact]
    public void Oversized_or_missing_identity_is_rejected()
    {
        Assert.False(PluginId.TryParse(null, out _));
        Assert.False(PluginId.TryParse(new string('a', 129), out _));
        Assert.True(PluginId.TryParse(new string('a', 128), out _));
    }
}
