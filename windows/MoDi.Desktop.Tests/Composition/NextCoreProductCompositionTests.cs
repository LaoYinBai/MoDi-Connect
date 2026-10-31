using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Sessions;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;

public sealed class NextCoreProductCompositionTests
{
    [Fact]
    public async Task External_sdk_consumer_reads_actual_registered_directories_without_gaining_core_authority()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        product.Peers.RememberPeer(PeerId.Parse("peer-from-nextcore"), "explicit local memory");
        var reader = new DirectoryReader();
        product.Host.RegisterExternal(new(DirectoryReader.Manifest, () => reader));
        await product.InitializeAsync(CancellationToken.None);
        await product.Host.ActivateExternalAsync(DirectoryReader.Manifest.Id);
        Assert.Equal("peer-from-nextcore", reader.SeenPeer);
        Assert.Equal(0, reader.SessionCount);
        Assert.False(product.Host.Snapshots.Single(entry => entry.Id == DirectoryReader.Manifest.Id).Protected);
    }

    private sealed class DirectoryReader : IPlugin
    {
        public static PluginManifest Manifest => new()
        {
            Id = PluginId.Parse("test.directory-reader"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "*",
            Roles = [PluginRole.CoreService], ServiceDependencies = [new(CapabilityId.Parse("peer.directory"), "*"), new(CapabilityId.Parse("session.directory"), "*")],
        };
        public string? SeenPeer;
        public int SessionCount = -1;
        public async Task InitializeAsync(IPluginContext context, CancellationToken token)
        {
            await using var peers = await context.Services.AcquireAsync<IPeerDirectory>(CapabilityId.Parse("peer.directory"), token);
            await using var sessions = await context.Services.AcquireAsync<ISessionDirectory>(CapabilityId.Parse("session.directory"), token);
            SeenPeer = peers.Service.GetSnapshot().Peers.Single().Id.Value;
            SessionCount = sessions.Service.GetSnapshot().Sessions.Count;
        }
        public Task ReleaseAsync(CancellationToken token) => Task.CompletedTask;
    }

    [Fact]
    public async Task Headless_product_registers_real_protected_services_and_never_requires_ui_or_audio()
    {
        using var temp = TempDirectory.Create();
        await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(CancellationToken.None);
        Assert.True(product.Host.CoreBootstrapSucceeded);
        var peers = Assert.Single(product.Host.Snapshots, entry => entry.Id.Value == "core.peers");
        var sessions = Assert.Single(product.Host.Snapshots, entry => entry.Id.Value == "core.sessions");
        Assert.True(peers.Protected); Assert.True(sessions.Protected);
        Assert.Equal(MoDi.Runtime.PluginRuntimeState.Initialized, peers.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => product.Host.DeactivateExternalAsync(peers.Id, CancellationToken.None));
        Assert.Empty(product.Sessions.GetSnapshot().Sessions);
    }

    [Fact]
    public async Task New_profile_has_one_owner_and_shutdown_preserves_its_own_identity()
    {
        using var temp = TempDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "config.json"), "{\"legacyTrustedPeer\":\"never-import\"}");
        var product = NextCoreProductComposition.Open(temp.Path);
        var identity = product.LocalPeer;
        Assert.Throws<IOException>(() => NextCoreProductComposition.Open(temp.Path));
        await product.InitializeAsync(CancellationToken.None);
        await product.ShutdownAsync(CancellationToken.None);
        await product.ShutdownAsync(CancellationToken.None);
        await using var reopened = NextCoreProductComposition.Open(temp.Path);
        Assert.Equal(identity, reopened.LocalPeer);
        Assert.Empty(reopened.State.GetSnapshot().Peers);
        Assert.True(File.Exists(Path.Combine(temp.Path, "config.json")));
    }
}
