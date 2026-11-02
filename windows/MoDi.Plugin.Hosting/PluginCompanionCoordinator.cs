using MoDi.App.Contracts;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Plugin.Hosting;

/// <summary>Native application management, not wire protocol or ordinary plugin authority.
/// Incoming DTOs must be delivered by the authenticated session owner. No source is guessed from an ID.</summary>
public sealed class PluginCompanionCoordinator(
    Func<ProtocolSessionBinding, bool> isCurrentAuthenticated,
    Func<string, Func<bool>, CancellationToken, CancellationToken, Task<PluginImportReview>> reviewSource,
    Func<Guid, bool, CancellationToken, Task<OperationResult>> confirmInstall,
    TimeProvider? clock = null, Func<IReadOnlyList<ProvidedService>>? getLocalCapabilities = null) : IPluginCompanionCommands, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private bool _closing;
    private Task? _shutdown;

    public Task<PluginCompanionSnapshot> ReceiveAsync(Guid requestId, ProtocolSessionBinding binding, PluginId pluginId,
        string source, IReadOnlyList<RemoteCapabilityRequirement> requirements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isCurrentAuthenticated(binding)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var identity = PluginSource.Parse(source);
        if (identity.Kind == PluginSourceKind.LocalFile || !PluginId.TryParse(pluginId.Value, out _) || requestId == Guid.Empty ||
            requirements.Count is 0 or > 32 || requirements.Any(item => item.CompanionPlugin != pluginId ||
                !CapabilityId.TryParse(item.CapabilityId.Value, out _) || !PluginVersionRange.IsValidRange(item.ContractRange)))
            throw new ArgumentException("Invalid coordinated request");
        var captured = requirements.ToArray();
        var local = getLocalCapabilities?.Invoke() ?? [];
        var alreadyAvailable = captured.All(requirement => local.Any(service => service.CapabilityId == requirement.CapabilityId &&
            PluginVersionRange.Matches(requirement.ContractRange, service.ContractVersion)));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_entries.TryGetValue(requestId, out var existing))
            {
                var prior = existing.Read();
                if (prior.Binding != binding || prior.PluginId != pluginId || prior.Source != identity.Identity || !existing.Requirements.SequenceEqual(captured))
                    throw new InvalidOperationException("Request identity cannot be rebound");
                return Task.FromResult(prior);
            }
            // Bounded replay window. Expired/terminal requests retain their IDs until host restart;
            // no automatic eviction can turn a delayed retransmission into fresh consent.
            if (_entries.Count >= 32) throw new InvalidOperationException("Companion request budget exceeded");
            var snapshot = new PluginCompanionSnapshot(requestId, binding, pluginId, identity.Identity,
                alreadyAvailable ? PluginCompanionPhase.Ready : PluginCompanionPhase.AwaitingConsent);
            _entries.Add(requestId, new(snapshot, captured, _clock.GetTimestamp()));
            return Task.FromResult(snapshot);
        }
    }

    private bool IsCurrent(Entry entry)
    {
        lock (_gate) if (_closing) return false;
        return !entry.Lifetime.IsCancellationRequested && _clock.GetElapsedTime(entry.Created) < TimeSpan.FromMinutes(10) &&
            isCurrentAuthenticated(entry.Read().Binding);
    }
    private async Task<bool> ReconcileAsync(Entry entry)
    {
        if (IsCurrent(entry))
        {
            var currentPhase = entry.Read().Phase;
            if (currentPhase is PluginCompanionPhase.AwaitingCapability or PluginCompanionPhase.Ready && getLocalCapabilities is { } read)
            {
                var published = read();
                var available = entry.Requirements.All(requirement => published.Any(service => service.CapabilityId == requirement.CapabilityId && PluginVersionRange.Matches(requirement.ContractRange, service.ContractVersion)));
                entry.Transition(currentPhase, available ? PluginCompanionPhase.Ready : PluginCompanionPhase.AwaitingCapability);
            }
            return true;
        }
        var phase = _clock.GetElapsedTime(entry.Created) >= TimeSpan.FromMinutes(10) ? PluginCompanionPhase.Expired : PluginCompanionPhase.Revoked;
        entry.End(phase); await entry.Lifetime.CancelAsync().ConfigureAwait(false); return false;
    }
    public async Task<IReadOnlyList<PluginCompanionSnapshot>> GetSnapshotsAsync(CancellationToken cancellationToken)
    {
        Entry[] entries; lock (_gate) { ObjectDisposedException.ThrowIf(_closing, this); entries = _entries.Values.ToArray(); }
        foreach (var entry in entries) { cancellationToken.ThrowIfCancellationRequested(); await ReconcileAsync(entry).ConfigureAwait(false); }
        return Array.AsReadOnly(entries.Select(item => item.Read()).ToArray());
    }
    public Task<PluginCompanionSnapshot> RespondAsync(Guid requestId, bool accepted, CancellationToken cancellationToken) =>
        ExecuteAsync(requestId, cancellationToken, async entry =>
        {
            if (!await ReconcileAsync(entry).ConfigureAwait(false) || entry.Read().Phase != PluginCompanionPhase.AwaitingConsent) return;
            if (!accepted) { entry.End(PluginCompanionPhase.Declined); await entry.Lifetime.CancelAsync().ConfigureAwait(false); return; }
            if (!entry.Transition(PluginCompanionPhase.AwaitingConsent, PluginCompanionPhase.Reviewing)) return;
            var snapshot = entry.Read();
            var review = await reviewSource(snapshot.Source, () => IsCurrent(entry), entry.Lifetime.Token, cancellationToken).ConfigureAwait(false);
            if (review.PluginId != snapshot.PluginId.Value || review.Source != snapshot.Source)
            {
                await confirmInstall(review.RequestId, false, CancellationToken.None).ConfigureAwait(false);
                entry.End(PluginCompanionPhase.Failed, "COMPANION_PACKAGE_MISMATCH"); await entry.Lifetime.CancelAsync().ConfigureAwait(false); return;
            }
            if (!await ReconcileAsync(entry).ConfigureAwait(false)) return;
            entry.Transition(PluginCompanionPhase.Reviewing, PluginCompanionPhase.AwaitingConfirmation, review);
        });
    public Task<PluginCompanionSnapshot> ConfirmInstallAsync(Guid requestId, bool accepted, CancellationToken cancellationToken) =>
        ExecuteAsync(requestId, cancellationToken, async entry =>
        {
            if (!await ReconcileAsync(entry).ConfigureAwait(false)) return;
            var prior = entry.Read();
            if (prior.Phase != PluginCompanionPhase.AwaitingConfirmation || prior.Review == null) return;
            if (!accepted)
            {
                await confirmInstall(prior.Review.RequestId, false, CancellationToken.None).ConfigureAwait(false);
                entry.End(PluginCompanionPhase.Declined); await entry.Lifetime.CancelAsync().ConfigureAwait(false); return;
            }
            if (!entry.Transition(PluginCompanionPhase.AwaitingConfirmation, PluginCompanionPhase.Installing)) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Lifetime.Token);
            var result = await confirmInstall(prior.Review.RequestId, true, linked.Token).ConfigureAwait(false);
            if (!await ReconcileAsync(entry).ConfigureAwait(false)) return;
            if (result.IsSuccess)
            {
                entry.Transition(PluginCompanionPhase.Installing, PluginCompanionPhase.AwaitingCapability);
                if (getLocalCapabilities != null)
                    await RefreshLocalCapabilitiesAsync(prior.Binding, getLocalCapabilities(), cancellationToken).ConfigureAwait(false);
            }
            else { entry.End(PluginCompanionPhase.Failed, result.ErrorCode); await entry.Lifetime.CancelAsync().ConfigureAwait(false); }
        });

    /// <summary>Native host consumer only. Feed capabilities actually published by active LOCAL plugins,
    /// not manifests/installation acknowledgements. Ready describes this request's local half only;
    /// the session owner must negotiate both halves before granting a remote business channel.</summary>
    public async Task RefreshLocalCapabilitiesAsync(ProtocolSessionBinding binding, IReadOnlyList<ProvidedService> capabilities, CancellationToken cancellationToken)
    {
        Entry[] entries; lock (_gate) { ObjectDisposedException.ThrowIf(_closing, this); entries = _entries.Values.ToArray(); }
        foreach (var entry in entries.Where(item => item.Read().Binding == binding))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ReconcileAsync(entry).ConfigureAwait(false)) continue;
            if (entry.Requirements.All(requirement => capabilities.Any(service => service.CapabilityId == requirement.CapabilityId &&
                PluginVersionRange.Matches(requirement.ContractRange, service.ContractVersion))))
                entry.Transition(PluginCompanionPhase.AwaitingCapability, PluginCompanionPhase.Ready);
        }
    }
    public async Task<PluginCompanionSnapshot> CancelAsync(Guid requestId, CancellationToken cancellationToken)
    {
        var entry = Find(requestId); entry.End(PluginCompanionPhase.Cancelled);
        await entry.Lifetime.CancelAsync().ConfigureAwait(false);
        // Await the download/install's real exit, even if its caller abandoned its wait.
        await entry.Operation.WaitAsync(cancellationToken).ConfigureAwait(false); entry.Operation.Release(); return entry.Read();
    }
    /// <summary>Native session-owner revocation. Cancel first, then drain every operation of this exact generation.</summary>
    public async Task RevokeBindingAsync(ProtocolSessionBinding binding, CancellationToken cancellationToken)
    {
        // Late cleanup remains idempotent after shutdown; this path can only revoke/drain, never create work.
        Entry[] entries; lock (_gate) entries = _entries.Values.Where(item => item.Read().Binding == binding).ToArray();
        foreach (var entry in entries) { entry.End(PluginCompanionPhase.Revoked); await entry.Lifetime.CancelAsync().ConfigureAwait(false); }
        foreach (var entry in entries) { await entry.Operation.WaitAsync(cancellationToken).ConfigureAwait(false); entry.Operation.Release(); }
    }
    private Entry Find(Guid id) { lock (_gate) { ObjectDisposedException.ThrowIf(_closing, this); return _entries.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException(); } }
    private async Task<PluginCompanionSnapshot> ExecuteAsync(Guid id, CancellationToken cancellationToken, Func<Entry, Task> body)
    {
        var entry = Find(id); await entry.Operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await body(entry).ConfigureAwait(false); }
        catch (OperationCanceledException)
        { entry.End(PluginCompanionPhase.Cancelled); await entry.Lifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception)
        { entry.End(PluginCompanionPhase.Failed, "COMPANION_OPERATION_REJECTED"); await entry.Lifetime.CancelAsync().ConfigureAwait(false); }
        finally { entry.Operation.Release(); }
        return entry.Read();
    }
    public ValueTask DisposeAsync()
    {
        Task task; lock (_gate) { _closing = true; task = _shutdown ??= StopAsync(_entries.Values.ToArray()); }
        return new(task);
    }
    private static async Task StopAsync(Entry[] entries)
    {
        foreach (var entry in entries) { entry.End(PluginCompanionPhase.Cancelled); await entry.Lifetime.CancelAsync().ConfigureAwait(false); }
        foreach (var entry in entries) { await entry.Operation.WaitAsync().ConfigureAwait(false); entry.Operation.Release(); }
    }
    private sealed class Entry(PluginCompanionSnapshot snapshot, RemoteCapabilityRequirement[] requirements, long created)
    {
        private readonly object _sync = new();
        private PluginCompanionSnapshot _snapshot = snapshot;
        public RemoteCapabilityRequirement[] Requirements { get; } = requirements;
        public long Created { get; } = created;
        public CancellationTokenSource Lifetime { get; } = new();
        public SemaphoreSlim Operation { get; } = new(1, 1);
        public PluginCompanionSnapshot Read() { lock (_sync) return _snapshot; }
        public bool Transition(PluginCompanionPhase expected, PluginCompanionPhase next, PluginImportReview? review = null)
        {
            lock (_sync) { if (_snapshot.Phase != expected || Terminal(_snapshot.Phase)) return false;
                _snapshot = _snapshot with { Phase = next, Review = review ?? _snapshot.Review }; return true; }
        }
        public void End(PluginCompanionPhase phase, string? code = null)
        { lock (_sync) if (!Terminal(_snapshot.Phase)) _snapshot = _snapshot with { Phase = phase, FailureCode = code }; }
        private static bool Terminal(PluginCompanionPhase phase) => phase is PluginCompanionPhase.Declined or
            PluginCompanionPhase.Cancelled or PluginCompanionPhase.Revoked or PluginCompanionPhase.Expired or PluginCompanionPhase.Failed;
    }
}
