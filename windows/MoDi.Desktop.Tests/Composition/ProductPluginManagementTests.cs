using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.Desktop.Composition;
using MoDi.Desktop.Tests.TestDoubles;
using Xunit;

namespace MoDi.Desktop.Tests.Composition;

public sealed class ProductPluginManagementTests
{
    [Fact]
    public async Task Repeated_import_business_uninstall_shutdown_preserves_native_lifetime_evidence()
    {
        for (var iteration = 0; iteration < 5; iteration++)
            await Real_package_uses_product_review_install_business_and_uninstall_without_a_private_test_factory();
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Corrupt_selection_cannot_hide_healthy_core_or_crash_catalog(bool invalidName)
    {
        using var temp = TempDirectory.Create();
        await using (var first = NextCoreProductComposition.Open(temp.Path)) await first.InitializeAsync(CancellationToken.None);
        var invalid = Path.Combine(temp.Path, "nextcore2/plugins/selected", invalidName ? "invalid name.json" : "test.broken.json"); File.WriteAllText(invalid, "{}");
        await using var restarted = NextCoreProductComposition.Open(temp.Path); await restarted.InitializeAsync(CancellationToken.None);
        Assert.True(restarted.Host.CoreBootstrapSucceeded);
        var snapshot = restarted.PluginCatalog.Snapshot;
        Assert.Contains(snapshot.Entries, item => item.Id == "core.peers" && item.IsEnabled);
        Assert.Equal(!invalidName, snapshot.CanImportExternal); Assert.True(File.Exists(invalid));
    }
    [Fact]
    public async Task External_inventory_cannot_override_protected_core_metadata_or_state()
    {
        using var temp = TempDirectory.Create();
        await using (var first = NextCoreProductComposition.Open(temp.Path)) await first.InitializeAsync(CancellationToken.None);
        var invalid = Path.Combine(temp.Path, "nextcore2/plugins/selected/core.peers.json"); File.WriteAllText(invalid, "{broken");
        await using var restarted = NextCoreProductComposition.Open(temp.Path); await restarted.InitializeAsync(CancellationToken.None);
        var core = restarted.PluginCatalog.Snapshot.Entries.Single(item => item.Id == "core.peers");
        Assert.True(core.IsBuiltIn); Assert.True(core.IsEnabled); Assert.Equal(MoDi.App.Contracts.PluginHealth.BuiltIn, core.Health);
        Assert.Equal("0.1.0", core.Developer.Version); Assert.True(File.Exists(invalid));
    }
    [Fact]
    public async Task Real_package_uses_product_review_install_business_and_uninstall_without_a_private_test_factory()
    {
        var temp = TempDirectory.Create(); var product = NextCoreProductComposition.Open(temp.Path); var closed = false;
        try {
        await product.InitializeAsync(CancellationToken.None);
        var review = await product.PluginImports.ReviewLocalPackageAsync(Package(), CancellationToken.None);
        Assert.DoesNotContain(product.Host.Snapshots, entry => entry.Id.Value == "sample.product-local");
        await Confirm(product, review);
        var id = PluginId.Parse("sample.product-local");
        Assert.False(product.Host.Snapshots.Single(entry => entry.Id == id).Protected);
        var one = product.Host.CreateBusiness(id, BusinessScope.Local); var two = product.Host.CreateBusiness(id, BusinessScope.Local);
        await one.StartAsync(); await two.StartAsync(); await one.StopAsync(CancellationToken.None);
        Assert.Equal(BusinessInstanceState.Running, two.Snapshot.State);
        var removed = await product.PluginCatalog.UninstallAsync(id.Value, CancellationToken.None);
        Assert.True(removed.IsSuccess, ((MoDi.Runtime.RuntimePluginCatalogService)product.PluginCatalog).LastDiagnostic?.Diagnostic ?? removed.ErrorCode);
        Assert.Equal(BusinessInstanceState.Stopped, two.Snapshot.State);
        Assert.DoesNotContain(product.PluginCatalog.Snapshot.Entries, entry => entry.Id == id.Value);
        await product.ShutdownAsync(default); closed = true;
        } catch (Exception error) {
            throw new AggregateException("Product management evidence at " + temp.Path + "; snapshots=" + string.Join(";", product.Host.Snapshots.Select(item => item.Id.Value + ":" + item.State + ":" + item.Failure)), error);
        } finally { if (closed) temp.Dispose(); } // Keep the original failure and retained writer/ownership evidence.

    }
    [Fact]
    public async Task Confirmed_inventory_restores_but_disabled_plugin_stays_disabled_after_restart()
    {
        using var temp = TempDirectory.Create();
        var id = PluginId.Parse("sample.product-local");
        await using (var first = NextCoreProductComposition.Open(temp.Path))
        {
            await first.InitializeAsync(CancellationToken.None);
            var review = await first.PluginImports.ReviewLocalPackageAsync(Package(), CancellationToken.None);
            await Confirm(first, review);
            Assert.NotNull(first.PluginCatalog.Snapshot.Entries.Single(entry => entry.Id == id.Value).Safety);
        }
        await using (var second = NextCoreProductComposition.Open(temp.Path))
        {
            await second.InitializeAsync(CancellationToken.None);
            Assert.Equal(MoDi.Runtime.PluginRuntimeState.Initialized, second.Host.Snapshots.Single(item => item.Id == id).State);
            Assert.True((await second.PluginCatalog.SetEnabledAsync(id.Value, false, CancellationToken.None)).IsSuccess);
        }
        await using (var third = NextCoreProductComposition.Open(temp.Path))
        {
            await third.InitializeAsync(CancellationToken.None);
            Assert.NotEqual(MoDi.Runtime.PluginRuntimeState.Initialized, third.Host.Snapshots.Single(item => item.Id == id).State);
            Assert.True((await third.PluginCatalog.SetEnabledAsync(id.Value, true, CancellationToken.None)).IsSuccess);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_approval_or_interrupted_activation_does_not_execute_on_restart(bool interrupted)
    {
        using var temp = TempDirectory.Create(); var id = PluginId.Parse("sample.product-local");
        await using (var first = NextCoreProductComposition.Open(temp.Path))
        {
            await first.InitializeAsync(CancellationToken.None);
            var review = await first.PluginImports.ReviewLocalPackageAsync(Package(), CancellationToken.None);
            await Confirm(first, review);
        }
        var inventory = new MoDi.Plugin.Hosting.PluginInventoryStore(Path.Combine(temp.Path, "nextcore2/plugins"), "windows-managed");
        if (interrupted)
        {
            var selected = inventory.ReadSelection(id)!;
            inventory.WriteOperation(new(1, id.Value, null, selected.PackageSha256, MoDi.Plugin.Hosting.PluginInstallStage.Activating));
        }
        else File.Delete(Path.Combine(temp.Path, "nextcore2/plugins/decisions", id.Value + ".json"));
        await using var restarted = NextCoreProductComposition.Open(temp.Path);
        await restarted.InitializeAsync(CancellationToken.None);
        Assert.True(restarted.Host.CoreBootstrapSucceeded);
        Assert.DoesNotContain(restarted.Host.Snapshots, item => item.Id == id);
        Assert.NotNull(inventory.ReadSelectedPackage(id)); // Recovery evidence/data was not erased.
        Assert.Null(restarted.PluginCatalog.Snapshot.Entries.Single(item => item.Id == id.Value).Safety);
    }
    [Theory]
    [InlineData(MoDi.Plugin.Hosting.PluginInstallStage.Committed)]
    [InlineData(MoDi.Plugin.Hosting.PluginInstallStage.PendingRestart)]
    public async Task Startup_requires_journal_hash_to_match_selected_inventory(MoDi.Plugin.Hosting.PluginInstallStage stage)
    {
        using var temp = TempDirectory.Create(); var id = PluginId.Parse("sample.product-local");
        await using (var first = NextCoreProductComposition.Open(temp.Path)) {
            await first.InitializeAsync(default);
            await Confirm(first, await first.PluginImports.ReviewLocalPackageAsync(Package(), default));
        }
        var inventory = new MoDi.Plugin.Hosting.PluginInventoryStore(Path.Combine(temp.Path, "nextcore2/plugins"), "windows-managed");
        inventory.WriteOperation(new(1, id.Value, null, new string('a', 64), stage));
        await using var restarted = NextCoreProductComposition.Open(temp.Path); await restarted.InitializeAsync(default);
        Assert.True(restarted.Host.CoreBootstrapSucceeded);
        Assert.DoesNotContain(restarted.Host.Snapshots, item => item.Id == id);
        Assert.NotNull(inventory.ReadSelectedPackage(id));
        Assert.False(restarted.PluginCatalog.Snapshot.Entries.Single(item => item.Id == id.Value).IsEnabled);
    }
    [Fact]
    public async Task Catalog_observes_background_release_and_closed_commands_cannot_restart_plugin()
    {
        using var temp = TempDirectory.Create(); await using var product = NextCoreProductComposition.Open(temp.Path);
        await product.InitializeAsync(CancellationToken.None);
        var review = await product.PluginImports.ReviewLocalPackageAsync(Package(), CancellationToken.None);
        await Confirm(product, review);
        var id = PluginId.Parse("sample.product-local"); var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        product.PluginCatalog.SnapshotChanged += _ => throw new ApplicationException("observer isolation");
        product.PluginCatalog.SnapshotChanged += snapshot => {
            if (snapshot.Entries.Any(entry => entry.Id == id.Value && !entry.IsEnabled)) released.TrySetResult();
        };
        await product.Host.DeactivateExternalAsync(id, CancellationToken.None);
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await product.ShutdownAsync(CancellationToken.None);
        Assert.False((await product.PluginCatalog.SetEnabledAsync(id.Value, true, CancellationToken.None)).IsSuccess);
        Assert.False((await product.PluginImports.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None)).IsSuccess);
    }
    [Fact]
    public async Task Reviewed_transport_package_is_attached_to_real_product_only_after_restart()
    {
        using var temp = TempDirectory.Create();
        await using (var first = NextCoreProductComposition.Open(temp.Path))
        {
            await first.InitializeAsync(default);
            var review = await first.PluginImports.ReviewLocalPackageAsync(Package(transport: true), default);
            await Confirm(first, review);
            Assert.Empty(first.Transports.GetProviders());
        }
        await using var restarted = NextCoreProductComposition.Open(temp.Path);
        await restarted.InitializeAsync(default);
        var provider = Assert.Single(restarted.Transports.GetProviders());
        Assert.Equal("sample.fifth", provider.Id.Value);
        Assert.Single(await restarted.Transports.DiscoverAsync(provider.Id, default));
        Assert.False((await restarted.PluginCatalog.SetEnabledAsync("sample.product-local", false, default)).IsSuccess);
        Assert.True(restarted.Host.CoreBootstrapSucceeded);
    }
    private static async Task Confirm(NextCoreProductComposition product, PluginImportReview review)
    {
        var result = await product.PluginImports.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None);
        Assert.True(result.IsSuccess, ((MoDi.Runtime.PluginImportCoordinator)product.PluginImports).LastDiagnostic?.Diagnostic ?? result.ErrorCode);
    }
    private static byte[] Package(bool transport = false)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "version.json"))) root = root.Parent;
        Assert.NotNull(root);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = Path.Combine(root.FullName, "windows/PluginFixtures/LocalProbe/bin", configuration, "net10.0");
        var files = new[] { "MoDi.Probe.Local.dll", "MoDi.Probe.Private.dll" }.ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(output, name)));
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new {
            schemaVersion = 1, id = "sample.product-local", publisher = "community.samples", version = "0.1.0", apiRange = "^0.1.7",
            platform = "windows-managed", roles = new[] { transport ? "transport" : "business" }, deployment = "single-end",
            entry = new { assembly = "MoDi.Probe.Local", type = transport ? "MoDi.Samples.LocalTransportPlugin" : "MoDi.Samples.LocalPlugin" },
            files = files.Select(pair => new { path = pair.Key, size = pair.Value.Length, sha256 = Convert.ToHexString(SHA256.HashData(pair.Value)) }),
        });
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var entry = zip.CreateEntry("plugin.json").Open()) entry.Write(manifest);
            foreach (var pair in files) { using var entry = zip.CreateEntry(pair.Key).Open(); entry.Write(pair.Value); }
        }
        return memory.ToArray();
    }
}
