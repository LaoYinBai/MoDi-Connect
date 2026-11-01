using System.Collections.Concurrent;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

public sealed class PluginRecoveryRequiredException : Exception
{
    public PluginRecoveryRequiredException() : base("A previous lifecycle was interrupted or cleanup is unconfirmed; reconcile owned resources before retry") { }
}
public sealed record PluginInstallationResult(PluginId Id, string Version, bool PendingRestart);

/// <summary>Host control service, not part of plugin SDK. Admission is mandatory and host supplied.
/// No implicit rollback/restart, no install scripts, no transport hot replacement. Production composition remains separate.</summary>
public sealed class PluginInstallationManager(PluginRuntimeHost host, PluginInventoryStore store,
    Func<PreparedPluginPackage, CancellationToken, Task> admission,
    Func<PreparedPluginPackage, HostPluginDefinition> definitionFactory)
{
    private readonly ConcurrentDictionary<PluginId, SemaphoreSlim> _operations = new();

    public Task<PluginInstallationResult> InstallAsync(VerifiedPluginPackage package, PluginSource source,
        PackageRiskReview review, CancellationToken cancellationToken) => InstallAsync(package, source, review, cancellationToken, null);

    public async Task<PluginInstallationResult> InstallAsync(VerifiedPluginPackage package, PluginSource source,
        PackageRiskReview review, CancellationToken cancellationToken, PackageRiskApproval? approval)
    {
        var id = package.Declaration.Manifest.Id;
        var gate = _operations.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var operationLock = store.BeginOperation(id);
            RejectProtected(id); RequireRecoveryResolved(id);
            review.RequireBoundTo(package.Sha256);
            approval?.RequireBoundTo(review);
            if (review.Status == PackageRiskStatus.Rejected || (review.Status != PackageRiskStatus.NoKnownRisk && approval == null))
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var candidate = store.Prepare(package, source);
            await admission(candidate, cancellationToken).ConfigureAwait(false); // Compatibility/permissions/tools are not inferred from hash.
            cancellationToken.ThrowIfCancellationRequested();
            store.RecordDecision(candidate, review, approval ?? PackageRiskApproval.Acknowledge(review));
            store.ReserveOwnership(candidate);
            store.DataDirectory(id);
            var prior = store.ReadSelectedPackage(id);
            var previousHash = prior?.Package.Sha256;
            var record = new PluginInstallOperation(1, id.Value, previousHash, package.Sha256, PluginInstallStage.Prepared);
            store.WriteOperation(record);
            if (package.Declaration.Manifest.Roles.Contains(PluginRole.Transport) || prior?.Package.Declaration.Manifest.Roles.Contains(PluginRole.Transport) == true)
            {
                store.WriteOperation(record with { Stage = PluginInstallStage.PendingRestart });
                store.CommitSelection(candidate, previousHash);
                return new(id, package.Declaration.Manifest.Version, true);
            }
            // Build the definition/snapshot without executing the entry before stopping any old implementation.
            var definition = definitionFactory(candidate);
            if (!ReferenceEquals(definition.Manifest, candidate.Package.Declaration.Manifest))
                throw new InvalidDataException("Host definition must use the reviewed immutable declaration");
            if (host.Snapshots.Any(snapshot => snapshot.Id == id))
            {
                store.WriteOperation(record with { Stage = PluginInstallStage.Stopping });
                var beforeStop = host.Snapshots.Single(snapshot => snapshot.Id == id);
                try { await host.DeactivateExternalAsync(id, CancellationToken.None).ConfigureAwait(false); }
                catch { store.WriteOperation(record with { Stage = StopFailureStage(id, beforeStop.InstanceId) }); throw; }
                store.WriteOperation(record with { Stage = PluginInstallStage.OldStopped });
            }
            cancellationToken.ThrowIfCancellationRequested(); // Never start candidate after a cancelled request to stop old.
            var candidateRegistered = false;
            try
            {
                host.ReplaceReleasedExternal(definition);
                candidateRegistered = true;
                store.WriteOperation(record with { Stage = PluginInstallStage.Activating });
                await host.ActivateExternalAsync(id).WaitAsync(cancellationToken).ConfigureAwait(false);
                store.WriteOperation(record with { Stage = PluginInstallStage.ReadyToCommit });
                store.CommitSelection(candidate, previousHash); // Last authoritative selection write, after actual activation.
                return new(id, package.Declaration.Manifest.Version, false);
            }
            catch
            {
                try
                {
                    if (candidateRegistered) await host.DeactivateExternalAsync(id, CancellationToken.None).ConfigureAwait(false);
                    store.WriteOperation(record with { Stage = PluginInstallStage.ActivationFailed });
                }
                catch { store.WriteOperation(record with { Stage = PluginInstallStage.CleanupFailed }); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task UninstallAsync(PluginId id, CancellationToken cancellationToken)
    {
        var gate = _operations.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var operationLock = store.BeginOperation(id);
            RejectProtected(id); RequireRecoveryResolved(id);
            var selected = store.ReadSelectedPackage(id);
            if (selected == null) return;
            if (selected.Package.Declaration.Manifest.Roles.Contains(PluginRole.Transport))
            {
                store.WriteOperation(new(1, id.Value, selected.Package.Sha256, selected.Package.Sha256, PluginInstallStage.RemovalPendingRestart));
                store.RemoveSelection(id, selected.Package.Sha256);
                return; // Running transport is untouched; next bootstrap no longer selects it.
            }
            var record = new PluginInstallOperation(1, id.Value, selected.Package.Sha256, selected.Package.Sha256, PluginInstallStage.Stopping);
            var beforeStop = host.Snapshots.SingleOrDefault(snapshot => snapshot.Id == id);
            store.WriteOperation(record);
            try
            {
                if (host.Snapshots.Any(snapshot => snapshot.Id == id)) await host.DeactivateExternalAsync(id, CancellationToken.None).ConfigureAwait(false);
                host.RemoveReleasedExternal(id);
                store.WriteOperation(record with { Stage = PluginInstallStage.ReadyToRemove });
                store.RemoveSelection(id, selected.Package.Sha256);
            }
            catch { store.WriteOperation(record with { Stage = beforeStop == null ? PluginInstallStage.Prepared : StopFailureStage(id, beforeStop.InstanceId) }); throw; }
        }
        finally { gate.Release(); }
    }
    private void RejectProtected(PluginId id)
    {
        if (host.Snapshots.Any(snapshot => snapshot.Id == id && snapshot.Protected))
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
    }
    private PluginInstallStage StopFailureStage(PluginId id, PluginInstanceId originalInstance)
    {
        var current = host.Snapshots.SingleOrDefault(snapshot => snapshot.Id == id);
        return current?.InstanceId == originalInstance && current.State == PluginRuntimeState.Initialized
            ? PluginInstallStage.Prepared : PluginInstallStage.StopFailed;
    }
    private void RequireRecoveryResolved(PluginId id)
    {
        if (store.ReadOperation(id)?.Stage is PluginInstallStage.Stopping or PluginInstallStage.Activating or
            PluginInstallStage.StopFailed or PluginInstallStage.CleanupFailed or PluginInstallStage.ReadyToCommit)
            throw new PluginRecoveryRequiredException();
    }
}
