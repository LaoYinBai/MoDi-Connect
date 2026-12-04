using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using MoDi.Runtime;

// Explicit self-authored SDK template verification, not an installed product admission bypass.
internal static class TemplatePackageExercise
{
    public static async Task<int> RunAsync(string input)
    {
        var profile = Path.Combine(Path.GetTempPath(), "modi-sdk-samples-" + Guid.NewGuid().ToString("N"));
        var host = new PluginRuntimeHost([]);
        var loads = new Dictionary<PluginId, ManagedPluginLoad>();
        try
        {
            await host.InitializeAsync();
            var store = new PluginInventoryStore(profile, "windows-managed");
            var source = PluginSource.Parse("https://github.com/community/sdk-samples");
            var manager = new PluginInstallationManager(host, store, (prepared, _) =>
            {
                var policy = new PluginAdmissionPolicy(PluginApiMetadata.Version, host.Declarations, [], [], []);
                if (policy.Check(prepared.Package.Declaration.Manifest).Count != 0) throw new InvalidDataException("Template admission failed");
                return Task.CompletedTask;
            }, prepared =>
            {
                var declaration = prepared.Package.Declaration;
                var snapshot = ManagedPackageSnapshot.Capture(Path.Combine(prepared.InventoryDirectory, "payload"), declaration.Files);
                return new(declaration.Manifest, () =>
                {
                    var loaded = ManagedPluginLoad.Create(snapshot, declaration.EntryAssembly, declaration.EntryType);
                    loads.Add(declaration.Manifest.Id, loaded); return loaded.Plugin;
                }, token => loads[declaration.Manifest.Id].ReleasePluginAsync(token), token => loads[declaration.Manifest.Id].UnloadAsync(token));
            });
            foreach (var name in new[] { "provider", "local", "peer" })
            {
                var bytes = File.ReadAllBytes(Path.Combine(input, name + ".zip"));
                var package = VerifiedPluginPackage.Read(bytes, Convert.ToHexString(SHA256.HashData(bytes)), "windows-managed");
                if (package.Declaration.Manifest.Id != PluginId.Parse("sample." + name)) throw new InvalidDataException("Only sample inventories permitted");
                var prepared = store.Prepare(package, source);
                await manager.InstallAsync(package, source, ManagedPackageRiskReviewer.Review(prepared), CancellationToken.None);
            }
            var localId = PluginId.Parse("sample.local");
            var first = host.CreateBusiness(localId, BusinessScope.Local);
            var second = host.CreateBusiness(localId, BusinessScope.Local);
            await first.StartAsync(); await second.StartAsync(); await first.StopAsync(CancellationToken.None);
            if (second.Snapshot.State != BusinessInstanceState.Running) throw new InvalidDataException("Independent instance was stopped");
            var consumerId = PluginId.Parse("sample.consumer");
            var consumer = new ServiceConsumer();
            host.RegisterExternal(new(new PluginManifest { Id = consumerId, Publisher = "sample.publisher", Version = "0.1.0", ApiRange = "^0.1.0",
                Roles = [PluginRole.Business], ServiceDependencies = [new(CapabilityId.Parse("sample.events"), "^0.1.0")] }, () => consumer));
            await host.ActivateExternalAsync(consumerId);
            if (!consumer.Called) throw new InvalidDataException("Provider service not consumed");
            await host.DeactivateExternalAsync(consumerId, CancellationToken.None);
            var peer = host.CreateBusiness(PluginId.Parse("sample.peer"), BusinessScope.ForPeer(PeerId.Parse("sample-remote")));
            try { await peer.StartAsync(); throw new InvalidDataException("Peer template must not pretend wire support"); }
            catch (Exception error) when (error is NotSupportedException or ServiceAccessException or MoDi.App.Contracts.Protocols.ProtocolCapabilityUnavailableException) { }
            await peer.StopAsync(CancellationToken.None);
            foreach (var name in new[] { "local", "peer", "provider" })
                await manager.UninstallAsync(PluginId.Parse("sample." + name), CancellationToken.None);
            if (second.Snapshot.State != BusinessInstanceState.Stopped) throw new InvalidDataException("Template owner leaked");
            Console.WriteLine(JsonSerializer.Serialize(new { sdk = PluginApiMetadata.Version, installed = 3, localIndependent = true,
                providerConsumed = consumer.Called, peerProtocolBlocked = true, cleaned = true, maliciousCodeIsolation = false }));
            return 0;
        }
        finally
        {
            await host.ShutdownAsync(CancellationToken.None);
            if (Path.GetDirectoryName(Path.GetFullPath(profile)) != Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                throw new InvalidOperationException("Unsafe sample cleanup");
            if (Directory.Exists(profile)) Directory.Delete(profile, true);
        }
    }
    private sealed class ServiceConsumer : IPlugin
    {
        public bool Called;
        public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        {
            await using var lease = await context.Services.AcquireAsync<IProgress<string>>(CapabilityId.Parse("sample.events"), cancellationToken);
            lease.Service.Report("sdk-template"); Called = true;
        }
        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
