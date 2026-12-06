using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class ExternalRuntimePluginTests
{
    [Fact]
    public async Task Real_external_binary_installs_through_inventory_and_lifecycle_manager()
    {
        var root = FindRoot(); var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = Path.Combine(root, "windows/PluginFixtures/LocalProbe/bin", config, "net10.0");
        var files = new[] { "MoDi.Probe.Local.dll", "MoDi.Probe.Private.dll" }
            .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(output, name)));
        var declaration = JsonSerializer.SerializeToUtf8Bytes(new {
            schemaVersion = 1, id = "test.installed", publisher = "test.publisher", version = "0.1.0", apiRange = "*",
            platform = "windows-managed", roles = new[] { "business" }, deployment = "single-end",
            entry = new { assembly = "MoDi.Probe.Local", type = "MoDi.Probe.Local.ProbePlugin" },
            serviceDependencies = new[] { new { capabilityId = "test.events", contractRange = "*" } },
            files = files.Select(pair => new { path = pair.Key, size = pair.Value.Length, sha256 = Convert.ToHexString(SHA256.HashData(pair.Value)) }),
        });
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var entry = archive.CreateEntry("plugin.json").Open()) entry.Write(declaration);
            foreach (var pair in files) { using var entry = archive.CreateEntry(pair.Key).Open(); entry.Write(pair.Value); }
        }
        var bytes = memory.ToArray();
        var package = VerifiedPluginPackage.Read(bytes, Convert.ToHexString(SHA256.HashData(bytes)), "windows-managed");
        var profile = Path.Combine(Path.GetTempPath(), "modi-nc2-installed-" + Guid.NewGuid().ToString("N"));
        var events = new EventCore();
        var manifest = PluginDependencyGraphTests.Manifest("core.events") with { ProvidedServices = [new(CapabilityId.Parse("test.events"), "0.1.0")] };
        var host = new PluginRuntimeHost([new(manifest, () => events)]);
        try
        {
            await host.InitializeAsync();
            var store = new PluginInventoryStore(profile, "windows-managed");
            var source = PluginSource.Parse("https://github.com/community/test");
            var reviewed = store.Prepare(package, source);
            var review = ManagedPackageRiskReviewer.Review(reviewed);
            Assert.Equal(PackageRiskStatus.NoKnownRisk, review.Status);
            Assert.Contains("malware-scan:not-performed", review.Coverage);
            Assert.False(review.ProvesMaliciousCodeIsolation);
            var policy = new PluginAdmissionPolicy("0.1.0", [manifest], [manifest.Id], [], []);
            ManagedPluginLoad? loaded = null;
            var manager = new PluginInstallationManager(host, store, (prepared, _) =>
            {
                Assert.Empty(policy.Check(prepared.Package.Declaration.Manifest));
                return Task.CompletedTask;
            }, prepared =>
            {
                var snapshot = ManagedPackageSnapshot.Capture(Path.Combine(prepared.InventoryDirectory, "payload"), prepared.Package.Declaration.Files);
                return new(prepared.Package.Declaration.Manifest,
                    () => { loaded = ManagedPluginLoad.Create(snapshot, prepared.Package.Declaration.EntryAssembly, prepared.Package.Declaration.EntryType); return loaded.Plugin; },
                    token => loaded!.ReleasePluginAsync(token), token => loaded!.UnloadAsync(token));
            });
            await manager.InstallAsync(package, source, review, CancellationToken.None);
            var business = host.CreateBusiness(package.Declaration.Manifest.Id, BusinessScope.Local);
            await business.StartAsync(); Assert.Equal(1, events.Count);
            await manager.UninstallAsync(package.Declaration.Manifest.Id, CancellationToken.None);
            Assert.Equal(BusinessInstanceState.Stopped, business.Snapshot.State);
            Assert.Throws<ObjectDisposedException>(() => loaded!.Plugin);
            Assert.Null(store.ReadSelection(package.Declaration.Manifest.Id));
        }
        finally
        {
            await host.ShutdownAsync(CancellationToken.None);
            if (Path.GetDirectoryName(Path.GetFullPath(profile)) != Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                throw new InvalidOperationException("Unsafe installed fixture cleanup");
            Directory.Delete(profile, true);
        }
    }
    [Fact]
    public async Task External_implementation_runs_inside_actual_host_and_code_unload_follows_owned_cleanup()
    {
        var root = FindRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = Path.Combine(root, "windows/PluginFixtures/LocalProbe/bin", config, "net10.0");
        var claims = new[] { "MoDi.Probe.Local.dll", "MoDi.Probe.Private.dll" }.Select(name =>
        {
            var file = Path.Combine(output, name);
            return new PackageFileClaim(name, new FileInfo(file).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
        }).ToArray();
        // Exact source fixture outputs only; unrelated build files are not accepted inventory.
        var inventory = Path.Combine(Path.GetTempPath(), "modi-nc2-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(inventory);
        try
        {
            foreach (var claim in claims) File.Copy(Path.Combine(output, claim.Path), Path.Combine(inventory, claim.Path));
            var snapshot = ManagedPackageSnapshot.Capture(inventory, claims);
            var logCap = CapabilityId.Parse("test.events");
            var logManifest = PluginDependencyGraphTests.Manifest("core.events") with { ProvidedServices = [new(logCap, "0.1.0")] };
            var events = new EventCore();
            var host = new PluginRuntimeHost([new(logManifest, () => events)]);
            var manifest = PluginDependencyGraphTests.Manifest("test.local") with { ServiceDependencies = [new(logCap, "*")] };
            ManagedPluginLoad? code = null;
            host.RegisterExternal(new(manifest,
                () => { code = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin"); return code.Plugin; },
                token => code!.ReleasePluginAsync(token), token => code!.UnloadAsync(token)));
            await host.InitializeAsync();
            await host.ActivateExternalAsync(manifest.Id);
            var business = host.CreateBusiness(manifest.Id, BusinessScope.Local);
            await business.StartAsync();
            Assert.Equal(BusinessInstanceState.Running, business.Snapshot.State);
            Assert.Equal(1, events.Count);
            await host.DeactivateExternalAsync(manifest.Id, CancellationToken.None);
            Assert.Equal(BusinessInstanceState.Stopped, business.Snapshot.State);
            Assert.Throws<ObjectDisposedException>(() => { _ = code!.Plugin; });
            await host.ShutdownAsync(CancellationToken.None);
        }
        finally
        {
            var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!Path.GetDirectoryName(Path.GetFullPath(inventory))!.Equals(parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe fixture cleanup target");
            Directory.Delete(inventory, recursive: true);
        }
    }

    [Fact]
    public async Task External_plugin_collectible_context_unloads_after_host_deactivation()
    {
        var root = FindRoot();
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var output = Path.Combine(root, "windows/PluginFixtures/LocalProbe/bin", config, "net10.0");
        var claims = new[] { "MoDi.Probe.Local.dll", "MoDi.Probe.Private.dll" }.Select(name =>
        {
            var file = Path.Combine(output, name);
            return new PackageFileClaim(name, new FileInfo(file).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
        }).ToArray();
        var inventory = Path.Combine(Path.GetTempPath(), "modi-nc2-alc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(inventory);
        try
        {
            foreach (var claim in claims) File.Copy(Path.Combine(output, claim.Path), Path.Combine(inventory, claim.Path));
            var snapshot = ManagedPackageSnapshot.Capture(inventory, claims);
            var logCap = CapabilityId.Parse("test.events");
            var logManifest = PluginDependencyGraphTests.Manifest("core.events") with { ProvidedServices = [new(logCap, "0.1.0")] };
            var events = new EventCore();
            var host = new PluginRuntimeHost([new(logManifest, () => events)]);
            var manifest = PluginDependencyGraphTests.Manifest("test.local") with { ServiceDependencies = [new(logCap, "*")] };
            await host.InitializeAsync();
            try
            {
                var alcRef = await RunAndDeactivateExternalAsync(host, manifest, snapshot);
                for (var i = 0; i < 10 && alcRef.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                Assert.False(alcRef.IsAlive);
                Assert.Equal(PluginRuntimeState.Released, host.Snapshots.Single(s => s.Id == manifest.Id).State);
            }
            finally { await host.ShutdownAsync(CancellationToken.None); }
        }
        finally
        {
            var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!Path.GetDirectoryName(Path.GetFullPath(inventory))!.Equals(parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe fixture cleanup target");
            Directory.Delete(inventory, recursive: true);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunAndDeactivateExternalAsync(PluginRuntimeHost host, PluginManifest manifest, ManagedPackageSnapshot snapshot)
    {
        ManagedPluginLoad? code = null;
        host.RegisterExternal(new(manifest,
            () => { code = ManagedPluginLoad.Create(snapshot, "MoDi.Probe.Local", "MoDi.Probe.Local.ProbePlugin"); return code.Plugin; },
            token => code!.ReleasePluginAsync(token), token => code!.UnloadAsync(token)));
        await host.ActivateExternalAsync(manifest.Id);
        var business = host.CreateBusiness(manifest.Id, BusinessScope.Local);
        await business.StartAsync();
        await host.DeactivateExternalAsync(manifest.Id, CancellationToken.None);
        return code!.CodeContext;
    }

    [Theory]
    [InlineData(PluginRole.DataPipeline)]
    [InlineData(PluginRole.Policy)]
    [InlineData(PluginRole.ExternalBridge)]
    public void Reserved_role_slots_are_rejected_fail_closed_at_runtime_registration(PluginRole role)
    {
        var manifest = PluginDependencyGraphTests.Manifest("test.reserved") with { Roles = [role] };
        var host = new PluginRuntimeHost([]);
        Assert.Throws<InvalidDataException>(() => host.RegisterExternal(new(manifest, () => new EventCore())));
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "version.json"))) return directory.FullName;
        throw new DirectoryNotFoundException();
    }
    private sealed class EventCore : IPlugin, IServicePlugin, IProgress<string>
    {
        public int Count { get; private set; }
        public void Report(string value) => Count++;
        public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IProgress<string>>(CapabilityId.Parse("test.events"), _ => this);
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
