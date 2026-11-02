using MoDi.App.Contracts.Channels;
using Xunit;

namespace MoDi.App.Contracts.Tests.Channels;
public sealed class ChannelPropertiesTests
{
    [Fact]
    public void Properties_are_bounded_immutable_data_not_owner_or_wire_instructions()
    {
        var values = new List<ChannelProperty> { new("audio.route", "2") }; var snapshot = new ChannelProperties(values);
        values.Clear(); Assert.Equal("2", Assert.Single(snapshot.Values).Value);
        Assert.Throws<ArgumentException>(() => new ChannelProperties([new("audio.route", "1"), new("audio.route", "2")]));
        Assert.Throws<ArgumentException>(() => new ChannelProperties([new("../../outside", "x")]));
        Assert.Throws<ArgumentException>(() => new ChannelProperties([new("audio.route", new string('x', 2049))]));
    }
}
