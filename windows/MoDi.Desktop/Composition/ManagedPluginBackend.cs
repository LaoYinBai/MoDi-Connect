using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;
using MoDi.Runtime;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Desktop.Composition;

/// <summary>Trusted native package boundary. Review never executes code; a confirmed, admitted
/// inventory is the only source used by the collectible loader. This is not a security sandbox.</summary>
internal sealed class ManagedPluginBackend : IAsyncDisposable
{
    private readonly MoDi.Sessions.TransportRuntime _transports;
    internal PluginInventoryStore Inventory { get; }
    internal PluginImportCoordinator Imports { get; }
    internal RuntimePluginCatalogService Catalog { get; }
    internal PluginCompanionCoordinator Companions { get; }
    internal PluginCompanionExchange CompanionExchange { get; }
    internal Dictionary<PluginId, string> RestoreFailures { get; } = [];

    internal async Task RestoreAndInitializeAsync(PluginRuntimeHost host)
    {
        var selected = new List<(PreparedPluginPackage Package, bool Enabled)>();
        IReadOnlyList<PluginId> ids;
        try { ids = Inventory.SelectionIds(); }
        catch (Exception error) { RestoreFailures[PluginId.Parse("modi.inventory")] = error.GetType().Name; await host.InitializeAsync().ConfigureAwait(false); return; }
        foreach (var id in ids)
        {
            try
            {
                var package = Inventory.ReadSelectedPackage(id) ?? throw new InvalidDataException("Missing inventory");
                if (host.Snapshots.Any(item => item.Id == id && item.Protected) || selected.Count + host.Declarations.Count >= 128)
                    throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                if (Inventory.ReadOperation(id)?.Stage is not (PluginInstallStage.Committed or PluginInstallStage.PendingRestart))
                    throw new PluginRecoveryRequiredException();
                var review = ManagedPackageRiskReviewer.Review(package);
                if (!Inventory.HasCurrentApproval(id, review)) throw new InvalidDataException("Current review requires confirmation");
                Catalog.RecordReview(id, review);
                selected.Add((package, Inventory.DesiredEnabled(id)));
            }
            catch (Exception error) { RestoreFailures[id] = error.GetType().Name; Catalog.RecordRestoreFailure(id, error.GetType().Name); }
        }
        // Exclude disabled/missing providers from the startup environment, with cascading checks.
        // No code executes while computing this set. Unrelated core initialization remains available.
        bool changed;
        do
        {
            changed = false;
            var available = host.Declarations.Concat(selected.Where(item => item.Enabled).Select(item => item.Package.Package.Declaration.Manifest)).ToArray();
            foreach (var item in selected.ToArray())
            {
                var manifest = item.Package.Package.Declaration.Manifest;
                var environment = item.Enabled ? available : host.Declarations.Concat(selected.Select(value => value.Package.Package.Declaration.Manifest)).ToArray();
                var policy = new PluginAdmissionPolicy(PluginApiMetadata.Version, environment,
                    host.Snapshots.Where(value => value.Protected).Select(value => value.Id), [], []);
                if (policy.Check(manifest).Count == 0) continue;
                RestoreFailures[manifest.Id] = "AdmissionRejected"; Catalog.RecordRestoreFailure(manifest.Id, "AdmissionRejected"); selected.Remove(item); changed = true;
            }
        } while (changed);
        foreach (var item in selected)
        {
            var manifest = item.Package.Package.Declaration.Manifest;
            // A disabled transport must not be registered: the host treats transport registration
            // before initialization as explicit restart-time selection.
            if (!item.Enabled && manifest.Roles.Contains(PluginRole.Transport)) continue;
            try { host.RegisterExternal(CreateDefinition(item.Package), item.Enabled); }
            catch (Exception error) { RestoreFailures[manifest.Id] = error.GetType().Name; Catalog.RecordRestoreFailure(manifest.Id, error.GetType().Name); }
        }
        await host.InitializeAsync().ConfigureAwait(false);
    }

    internal ManagedPluginBackend(string profile, PluginRuntimeHost host, IProtocolControl protocol, MoDi.Sessions.TransportRuntime transports)
    {
        _transports = transports;
        Inventory = new PluginInventoryStore(Path.Combine(profile, "nextcore2", "plugins"), "windows-managed");
        var manager = new PluginInstallationManager(host, Inventory, (prepared, token) =>
        {
            token.ThrowIfCancellationRequested();
            var protectedIds = host.Snapshots.Where(item => item.Protected).Select(item => item.Id);
            var policy = new PluginAdmissionPolicy(PluginApiMetadata.Version,
                host.Declarations, protectedIds, [], []);
            if (policy.Check(prepared.Package.Declaration.Manifest).Count != 0)
                throw new ServiceAccessException(PluginFailureCode.Incompatible);
            return Task.CompletedTask;
        }, CreateDefinition);
        Imports = new PluginImportCoordinator(Inventory, manager, ManagedPackageRiskReviewer.Review);
        Companions = new PluginCompanionCoordinator(protocol.IsCurrentAuthenticated, Imports.ReviewScopedSourceAsync,
            Imports.ConfirmInstallAsync, getLocalCapabilities: () =>
            {
                var active = host.Snapshots.Where(item => item.State == PluginRuntimeState.Initialized && item.Failure == null).Select(item => item.Id).ToHashSet();
                return host.Declarations.Where(item => active.Contains(item.Id)).SelectMany(item => item.ProvidedServices).ToArray();
            });
        CompanionExchange = new(Companions, protocol.IsCurrentAuthenticated);
        // The native UI supplies bytes to the review/confirmation port. ImportAsync must not
        // silently run an unreviewed picker result or claim that a canceled chooser installed it.
        Catalog = new RuntimePluginCatalogService(host, Inventory, manager,
            _ => throw new InvalidOperationException("Use the explicit package review and confirmation port"));
        Catalog.AttachHostNotifications();
        Imports.ReviewChanged += Catalog.RecordReview;
    }

    private HostPluginDefinition CreateDefinition(PreparedPluginPackage prepared)
    {
        var declaration = prepared.Package.Declaration;
        var snapshot = ManagedPackageSnapshot.Capture(Path.Combine(prepared.InventoryDirectory, "payload"), declaration.Files);
        ManagedPluginLoad? loaded = null;
        return new(declaration.Manifest,
            () => (loaded = ManagedPluginLoad.Create(snapshot, declaration.EntryAssembly, declaration.EntryType)).Plugin,
            token => loaded?.ReleasePluginAsync(token) ?? Task.CompletedTask,
            token => loaded?.UnloadAsync(token) ?? Task.CompletedTask,
            (plugin, context, token) => _transports.AttachAsync(declaration.Manifest, plugin, context, token));
    }

    public async ValueTask DisposeAsync()
    {
        await CompanionExchange.CloseAsync().ConfigureAwait(false);
        await Companions.DisposeAsync().ConfigureAwait(false);
        await Imports.DisposeAsync().ConfigureAwait(false);
        Imports.ReviewChanged -= Catalog.RecordReview; await Catalog.DisposeAsync().ConfigureAwait(false);
    }
}
