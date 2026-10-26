using System.Xml.Linq;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class PluginApiMetadataTests
{
    [Fact]
    public void Sdk_identity_reads_its_own_authority_not_product_version()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "plugin-api.props"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var document = XDocument.Load(Path.Combine(directory.FullName, "plugin-api.props"));
        Assert.Equal(document.Descendants("MoDiPluginApiVersion").Single().Value, PluginApiMetadata.Version);
        Assert.Equal(int.Parse(document.Descendants("MoDiPluginAbiEpoch").Single().Value), PluginApiMetadata.AbiEpoch);
        Assert.Equal(new Version(PluginApiMetadata.AbiEpoch, 0, 0, 0), typeof(IPlugin).Assembly.GetName().Version);
    }
}
