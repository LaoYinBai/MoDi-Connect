using System.Security.Cryptography;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class ExternalRuntimePluginTests
{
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
