using MoDi.App.Contracts;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class RuntimePluginCatalogTests
{
    [Fact]
    public async Task Existing_catalog_contract_reports_real_core_and_blocks_core_actions()
    {
        var root = Path.Combine(Path.GetTempPath(), "modi-nc2-catalog-" + Guid.NewGuid().ToString("N"));
        var manifest = PluginDependencyGraphTests.Manifest("core.example");
        var host = new PluginRuntimeHost([new(manifest, () => new Probe())]);
        await host.InitializeAsync();
        try
        {
            var store = new PluginInventoryStore(root, "windows-managed");
            var manager = new PluginInstallationManager(host, store, (_, _) => Task.CompletedTask,
                package => new(package.Package.Declaration.Manifest, () => new Probe()));
            IPluginCatalogService catalog = new RuntimePluginCatalogService(host, store, manager,
                _ => Task.FromResult<PluginImportRequest?>(null));
            var entry = Assert.Single(catalog.Snapshot.Entries);
            Assert.True(entry.IsBuiltIn); Assert.True(entry.IsEnabled); Assert.False(entry.CanUninstall);
            Assert.False(entry.CanToggle); Assert.Null(entry.Safety);
            Assert.False((await catalog.SetEnabledAsync(manifest.Id.Value, false, CancellationToken.None)).IsSuccess);
            Assert.False((await catalog.UninstallAsync(manifest.Id.Value, CancellationToken.None)).IsSuccess);
            Assert.True((await catalog.ImportAsync(CancellationToken.None)).IsSuccess); // User cancelled, no code runs.
            var external = PluginDependencyGraphTests.Manifest("community.local");
            host.RegisterExternal(new(external, () => new Probe()));
            var notifications = 0;
            catalog.SnapshotChanged += _ => throw new ApplicationException("injected observer failure");
            catalog.SnapshotChanged += _ => notifications++;
            Assert.True((await catalog.SetEnabledAsync(external.Id.Value, true, CancellationToken.None)).IsSuccess);
            Assert.Equal(1, notifications);
            Assert.True(host.CoreBootstrapSucceeded);
        }
        finally
        {
            await host.ShutdownAsync(CancellationToken.None);
            if (Path.GetDirectoryName(Path.GetFullPath(root)) != Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                throw new InvalidOperationException("Unsafe catalog fixture cleanup");
            Directory.Delete(root, true);
        }
    }
    private sealed class Probe : IPlugin
    {
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
