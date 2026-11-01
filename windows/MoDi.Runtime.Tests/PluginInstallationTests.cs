using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PluginInstallationTests
{
    [Fact]
    public async Task Import_review_does_not_execute_and_confirmation_cannot_be_replayed()
    {
        using var fixture = new InstallationFixture(); var probe = new Probe();
        await using var coordinator = new PluginImportCoordinator(fixture.Store, fixture.Manager(_ => probe),
            prepared => new(prepared.Package.Sha256, "test.1", "self-authored-only", PackageRiskStatus.RiskDetected, ["warning"]));
        var bytes = fixture.Archive("0.1.0");
        var review = await coordinator.ReviewLocalPackageAsync(bytes, CancellationToken.None);
        Array.Clear(bytes);
        Assert.Equal(0, probe.Starts); Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        Assert.Equal("local:import", review.Source);
        Assert.False((await coordinator.ConfirmInstallAsync(Guid.NewGuid(), true, CancellationToken.None)).IsSuccess);
        Assert.True((await coordinator.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None)).IsSuccess);
        Assert.Equal(1, probe.Starts);
        Assert.False((await coordinator.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None)).IsSuccess);
        Assert.Equal(1, probe.Starts);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Rejecting_or_disposing_a_review_never_executes_the_package()
    {
        using var fixture = new InstallationFixture(); var calls = 0;
        var coordinator = new PluginImportCoordinator(fixture.Store, fixture.Manager(_ => { calls++; return new Probe(); }),
            prepared => new(prepared.Package.Sha256, "test.1", "self-authored-only", PackageRiskStatus.NoKnownRisk, []));
        var review = await coordinator.ReviewLocalPackageAsync(fixture.Archive("0.1.0"), CancellationToken.None);
        Assert.True((await coordinator.ConfirmInstallAsync(review.RequestId, false, CancellationToken.None)).IsSuccess);
        var pending = await coordinator.ReviewLocalPackageAsync(fixture.Archive("0.2.0"), CancellationToken.None);
        await coordinator.DisposeAsync();
        Assert.False((await coordinator.ConfirmInstallAsync(pending.RequestId, true, CancellationToken.None)).IsSuccess);
        Assert.Equal(0, calls); Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Risk_findings_need_exact_acknowledgement_but_are_not_an_official_whitelist()
    {
        using var fixture = new InstallationFixture(); var probe = new Probe(); var manager = fixture.Manager(_ => probe);
        var package = fixture.Package("0.1.0");
        var review = new PackageRiskReview(package.Sha256, "test.risk.1", "metadata only", PackageRiskStatus.RiskDetected, ["known-indicator"]);
        await Assert.ThrowsAsync<ServiceAccessException>(() => manager.InstallAsync(package, fixture.Source, review, CancellationToken.None));
        Assert.Equal(0, probe.Starts);
        await manager.InstallAsync(package, fixture.Source, review, CancellationToken.None, PackageRiskApproval.Acknowledge(review));
        Assert.Equal(1, probe.Starts); Assert.NotNull(fixture.Store.ReadSelection(fixture.Id));
        Assert.True(review.RequiresInstallationIsolation); Assert.True(review.RequiresOwnedResources);
        Assert.False(review.ProvesMaliciousCodeIsolation);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Acknowledgement_for_different_evidence_cannot_authorize_execution()
    {
        using var fixture = new InstallationFixture(); var calls = 0; var manager = fixture.Manager(_ => { calls++; return new Probe(); });
        var package = fixture.Package("0.1.0");
        var approved = fixture.Review("0.1.0");
        var changed = new PackageRiskReview(package.Sha256, "new.rules", "different coverage", PackageRiskStatus.Incomplete, ["unreviewed"]);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.InstallAsync(package, fixture.Source, changed, CancellationToken.None, PackageRiskApproval.Acknowledge(approved)));
        Assert.Equal(0, calls); Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Catalog_review_is_bound_to_selected_bytes_and_failed_attempt_never_certifies_installed_package()
    {
        using var fixture = new InstallationFixture();
        var package = fixture.Package("0.1.0");
        var review = fixture.Review("0.1.0");
        var manager = fixture.Manager(_ => new Probe());
        var catalog = new RuntimePluginCatalogService(fixture.Host, fixture.Store, manager,
            _ => Task.FromResult<PluginImportRequest?>(new(package, fixture.Source, review)));
        Assert.True((await catalog.ImportAsync(CancellationToken.None)).IsSuccess);
        var selected = Assert.Single(catalog.Snapshot.Entries);
        Assert.Equal(MoDi.App.Contracts.PluginRiskReviewStatus.NoKnownRisk, selected.Safety!.Status);
        Assert.Equal(MoDi.App.Contracts.PluginIsolationSupport.NotProvided, selected.Safety.MaliciousCodeIsolation);
        package = fixture.Package("0.2.0");
        review = new(package.Sha256, "test.2", "metadata only", PackageRiskStatus.Incomplete, ["not all files inspected"]);
        Assert.False((await catalog.ImportAsync(CancellationToken.None)).IsSuccess);
        Assert.Equal(MoDi.App.Contracts.PluginRiskReviewStatus.Incomplete, catalog.Snapshot.LastImportReview!.Status);
        Assert.Equal("0.1.0", fixture.Store.ReadSelection(fixture.Id)!.Version);
        Assert.Equal("test.1", Assert.Single(catalog.Snapshot.Entries).Safety!.RuleVersion);
        // A restarted catalog has no current review receipt; it must not infer one from an enabled plugin.
        var restarted = new RuntimePluginCatalogService(fixture.Host, fixture.Store, manager, _ => Task.FromResult<PluginImportRequest?>(null));
        Assert.Null(Assert.Single(restarted.Snapshot.Entries).Safety);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Dependent_precondition_rejection_does_not_quarantine_an_untouched_provider()
    {
        using var fixture = new InstallationFixture();
        var manager = fixture.Manager(_ => new Probe());
        await manager.InstallAsync(fixture.Package("0.1.0"), fixture.Source, fixture.Review("0.1.0"), CancellationToken.None);
        var dependent = PluginDependencyGraphTests.Manifest("community.dependent") with { PackageDependencies = [new(fixture.Id, "*")] };
        fixture.Host.RegisterExternal(new(dependent, () => new Probe()));
        await fixture.Host.ActivateExternalAsync(dependent.Id);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.UninstallAsync(fixture.Id, CancellationToken.None));
        Assert.Equal(PluginInstallStage.Prepared, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        await fixture.Host.DeactivateExternalAsync(dependent.Id, CancellationToken.None);
        await manager.UninstallAsync(fixture.Id, CancellationToken.None);
        Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Transport_removal_only_changes_next_start_selection_and_does_not_hot_stop()
    {
        using var fixture = new InstallationFixture();
        var package = fixture.Package("0.1.0", "transport");
        var prepared = fixture.Store.Prepare(package, fixture.Source); fixture.Store.CommitSelection(prepared, null);
        var host = new PluginRuntimeHost([]); var transport = new TransportProbe();
        host.RegisterExternal(new(package.Declaration.Manifest, () => transport)); await host.InitializeAsync();
        var manager = new PluginInstallationManager(host, fixture.Store, (_, _) => Task.CompletedTask,
            candidate => new(candidate.Package.Declaration.Manifest, () => transport));
        await manager.UninstallAsync(fixture.Id, CancellationToken.None);
        Assert.Equal(0, transport.Releases);
        Assert.Equal(PluginRuntimeState.Initialized, host.Snapshots.Single().State);
        Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        Assert.Equal(PluginInstallStage.RemovalPendingRestart, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        await host.ShutdownAsync(CancellationToken.None); Assert.Equal(1, transport.Releases);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Stop_failure_does_not_start_candidate_or_advance_selection()
    {
        using var fixture = new InstallationFixture();
        var old = new Probe { FailRelease = true }; var candidate = new Probe();
        var manager = fixture.Manager(package => package.Package.Declaration.Manifest.Version == "0.1.0" ? old : candidate);
        await manager.InstallAsync(fixture.Package("0.1.0"), fixture.Source, fixture.Review("0.1.0"), CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.InstallAsync(fixture.Package("0.2.0"), fixture.Source, fixture.Review("0.2.0"), CancellationToken.None));
        Assert.Equal(0, candidate.Starts);
        Assert.Equal("0.1.0", fixture.Store.ReadSelection(fixture.Id)!.Version);
        Assert.Equal(PluginInstallStage.StopFailed, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Host.ShutdownAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Activation_failure_cleans_candidate_without_automatically_restarting_old()
    {
        using var fixture = new InstallationFixture();
        var old = new Probe(); var candidate = new Probe { FailInitialize = true };
        var manager = fixture.Manager(package => package.Package.Declaration.Manifest.Version == "0.1.0" ? old : candidate);
        await manager.InstallAsync(fixture.Package("0.1.0"), fixture.Source, fixture.Review("0.1.0"), CancellationToken.None);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.InstallAsync(fixture.Package("0.2.0"), fixture.Source, fixture.Review("0.2.0"), CancellationToken.None));
        Assert.Equal(1, old.Starts); Assert.Equal(1, old.Releases); Assert.Equal(1, candidate.Releases);
        Assert.Equal("0.1.0", fixture.Store.ReadSelection(fixture.Id)!.Version);
        Assert.Equal(PluginInstallStage.ActivationFailed, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Successful_replacement_commits_last_and_uninstall_keeps_data_and_old_inventory()
    {
        using var fixture = new InstallationFixture();
        var probes = new List<Probe>();
        var manager = fixture.Manager(_ => { var probe = new Probe(); probes.Add(probe); return probe; });
        await manager.InstallAsync(fixture.Package("0.1.0"), fixture.Source, fixture.Review("0.1.0"), CancellationToken.None);
        await manager.InstallAsync(fixture.Package("0.2.0"), fixture.Source, fixture.Review("0.2.0"), CancellationToken.None);
        Assert.Equal("0.2.0", fixture.Store.ReadSelection(fixture.Id)!.Version);
        Assert.Equal(PluginInstallStage.Committed, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        Assert.Equal(1, probes[0].Releases); Assert.Equal(1, probes[1].Starts);
        var data = fixture.Store.DataDirectory(fixture.Id); File.WriteAllText(Path.Combine(data, "keep.txt"), "keep");
        await manager.UninstallAsync(fixture.Id, CancellationToken.None);
        Assert.Null(fixture.Store.ReadSelection(fixture.Id)); Assert.True(File.Exists(Path.Combine(data, "keep.txt")));
        Assert.Equal(PluginInstallStage.Uninstalled, fixture.Store.ReadOperation(fixture.Id)!.Stage);
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, "inventories")));
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Unfinished_operation_is_reported_on_reopen_and_never_resumes_candidate()
    {
        using var fixture = new InstallationFixture();
        var package = fixture.Package("0.1.0");
        var prepared = fixture.Store.Prepare(package, fixture.Source); fixture.Store.CommitSelection(prepared, null);
        fixture.Store.WriteOperation(new PluginInstallOperation(1, fixture.Id.Value, package.Sha256, fixture.Package("0.2.0").Sha256, PluginInstallStage.Activating));
        var calls = 0; var manager = fixture.Manager(_ => { calls++; return new Probe(); });
        await Assert.ThrowsAsync<PluginRecoveryRequiredException>(() => manager.InstallAsync(fixture.Package("0.2.0"), fixture.Source, fixture.Review("0.2.0"), CancellationToken.None));
        Assert.Equal(0, calls); Assert.Equal("0.1.0", fixture.Store.ReadSelection(fixture.Id)!.Version);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Incomplete_or_wrong_hash_review_cannot_execute_factory()
    {
        using var fixture = new InstallationFixture();
        var calls = 0; var manager = fixture.Manager(_ => { calls++; return new Probe(); });
        var package = fixture.Package("0.1.0");
        var incomplete = new PackageRiskReview(package.Sha256, "test.1", "synthetic-checks", PackageRiskStatus.Incomplete, []);
        await Assert.ThrowsAnyAsync<Exception>(() => manager.InstallAsync(package, fixture.Source, incomplete, CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => manager.InstallAsync(package, fixture.Source, fixture.Review("0.2.0"), CancellationToken.None));
        Assert.Equal(0, calls); Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Public_source_download_still_requires_exact_confirmation_and_preserves_source_binding()
    {
        using var fixture = new InstallationFixture(); var bytes = fixture.Archive("0.1.0"); var probe = new Probe();
        var hash = fixture.Package("0.1.0").Sha256;
        using var client = new PluginSourceMetadataClient(new PublicSourceHandler(bytes, hash));
        await using var coordinator = new PluginImportCoordinator(fixture.Store, fixture.Manager(_ => probe),
            package => new(package.Package.Sha256, "test.1", "synthetic-only", PackageRiskStatus.NoKnownRisk, []), sources: client);
        var review = await coordinator.ReviewSourceAsync(fixture.Source.Identity, CancellationToken.None);
        Assert.Equal(fixture.Source.Identity, review.Source); Assert.Equal(0, probe.Starts); Assert.Null(fixture.Store.ReadSelection(fixture.Id));
        Assert.True((await coordinator.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None)).IsSuccess);
        Assert.Equal(1, probe.Starts); Assert.Equal(fixture.Source.Identity, fixture.Store.ReadSelection(fixture.Id)!.Source);
        await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    [Fact]
    public async Task Scoped_review_cannot_be_confirmed_after_peer_context_revocation_even_through_raw_import_port()
    {
        using var fixture = new InstallationFixture(); var bytes = fixture.Archive("0.1.0"); var probe = new Probe(); var current = true;
        using var client = new PluginSourceMetadataClient(new PublicSourceHandler(bytes, fixture.Package("0.1.0").Sha256));
        await using var coordinator = new PluginImportCoordinator(fixture.Store, fixture.Manager(_ => probe),
            package => new(package.Package.Sha256, "test.1", "synthetic-only", PackageRiskStatus.NoKnownRisk, []), sources: client);
        var review = await coordinator.ReviewScopedSourceAsync(fixture.Source.Identity, () => current, CancellationToken.None, CancellationToken.None);
        current = false;
        Assert.False((await coordinator.ConfirmInstallAsync(review.RequestId, true, CancellationToken.None)).IsSuccess);
        Assert.Equal(0, probe.Starts); Assert.Null(fixture.Store.ReadSelection(fixture.Id)); await fixture.Host.ShutdownAsync(CancellationToken.None);
    }
    private sealed class PublicSourceHandler(byte[] bytes, string hash) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                Content = request.RequestUri!.Host == "api.github.com"
                    ? new StringContent(JsonSerializer.Serialize(new { tag_name = "v0.1.0", draft = false,
                        assets = new[] { new { name = "modi-plugin-windows-managed.zip", browser_download_url = "https://example.org/plugin.zip", digest = "sha256:" + hash } } }))
                    : new ByteArrayContent(bytes)
            });
        }
    }
    private class Probe : IPlugin
    {
        public bool FailRelease, FailInitialize;
        public int Starts, Releases;
        public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
        { Starts++; if (FailInitialize) throw new IOException("injected activation failure"); return Task.CompletedTask; }
        public Task ReleaseAsync(CancellationToken cancellationToken)
        { Releases++; if (FailRelease) throw new IOException("injected cleanup failure"); return Task.CompletedTask; }
    }
    private sealed class TransportProbe : Probe, MoDi.App.Contracts.Transports.ITransport
    {
        public MoDi.App.Contracts.Transports.TransportProviderDescriptor Descriptor { get; } =
            new(TransportProviderId.Parse("community.test"), MoDi.App.Contracts.Transports.TransportDeliveryMode.Message, 1024);
    }
    private sealed class InstallationFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "modi-nc2-install-" + Guid.NewGuid().ToString("N"));
        public PluginInventoryStore Store { get; }
        public PluginRuntimeHost Host { get; } = new([]);
        public PluginId Id { get; } = PluginId.Parse("community.test");
        public PluginSource Source { get; } = PluginSource.Parse("https://github.com/community/plugin");
        private readonly Dictionary<string, VerifiedPluginPackage> _packages = [];
        private readonly Dictionary<string, byte[]> _archives = [];
        public byte[] Archive(string version) { Package(version); return _archives[version + "/business"].ToArray(); }
        public InstallationFixture() { Store = new(Root, "windows-managed"); Host.InitializeAsync().GetAwaiter().GetResult(); }
        public PluginInstallationManager Manager(Func<PreparedPluginPackage, IPlugin> create) => new(Host, Store,
            (package, _) => Task.CompletedTask, package => new(package.Package.Declaration.Manifest, () => create(package)));
        public PackageRiskReview Review(string version) => new(Package(version).Sha256, "test.1", "self-authored-synthetic-fixture", PackageRiskStatus.NoKnownRisk, []);
        public VerifiedPluginPackage Package(string version, string role = "business")
        {
            var key = version + "/" + role;
            if (_packages.TryGetValue(key, out var cached)) return cached;
            var payload = "{}"u8.ToArray();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion = 1, id = Id.Value, publisher = "community.publisher", version, apiRange = "*", platform = "windows-managed",
                roles = new[] { role }, deployment = "single-end", entry = new { assembly = "Test.Local", type = "Test.Local.Plugin" },
                files = new[] { new { path = "value.json", size = payload.Length, sha256 = Convert.ToHexString(SHA256.HashData(payload)) } },
            });
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                using (var entry = archive.CreateEntry("plugin.json").Open()) entry.Write(manifest);
                using (var entry = archive.CreateEntry("value.json").Open()) entry.Write(payload);
            }
            var bytes = memory.ToArray();
            _archives[key] = bytes;
            return _packages[key] = VerifiedPluginPackage.Read(bytes, Convert.ToHexString(SHA256.HashData(bytes)), "windows-managed");
        }
        public void Dispose()
        {
            if (Path.GetDirectoryName(Path.GetFullPath(Root)) != Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar))
                throw new InvalidOperationException("Unsafe cleanup target");
            Directory.Delete(Root, true);
        }
    }
}
