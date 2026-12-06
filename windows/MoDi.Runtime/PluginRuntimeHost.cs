using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

public enum PluginRuntimeState { Registered, PendingRestart, Initializing, Initialized, Releasing, Released, InitializeFailed, ReleaseFailed }
public sealed record PluginRuntimeSnapshot(PluginId Id, PluginInstanceId InstanceId, bool Protected,
    PluginRuntimeState State, PluginFailure? Failure);
public sealed record HostPluginDefinition(PluginManifest Manifest, Func<IPlugin> Create,
    Func<CancellationToken, Task>? ReleaseImplementation = null, Func<CancellationToken, Task>? ReleaseCode = null,
    Func<IPlugin, IPluginContext, CancellationToken, Task>? AttachNative = null);

/// <summary>
/// Minimal controlled composition host. Definitions must come from admitted, immutable packages
/// (P03 executes self-authored fixtures only). Core authority belongs to host composition, not role claims.
/// Bootstrap success is not application/peer/protocol Ready. No UI or business is needed to bootstrap.
/// </summary>
public sealed class PluginRuntimeHost
{
    private readonly object _gate = new();
    private readonly Dictionary<PluginId, Entry> _entries = [];
    private readonly ScopedServiceRegistry _services;
    private readonly List<Entry> _activationOrder = [];
    private Task? _initialization, _shutdown;
    private bool _shuttingDown, _coreSucceeded;
    private int _notificationQueued;
    public event Action? SnapshotChanged;

    public PluginRuntimeHost(IEnumerable<HostPluginDefinition> trustedCore)
    {
        var definitions = trustedCore.Take(129).ToArray();
        if (definitions.Length > 128) throw new InvalidDataException("Core composition budget exceeded");
        foreach (var definition in definitions)
        {
            Validate(definition);
            if (!_entries.TryAdd(definition.Manifest.Id, new Entry(definition, true, QueueSnapshotChanged)))
                throw new InvalidDataException("Duplicate core identity");
        }
        var reserved = definitions.SelectMany(definition => definition.Manifest.ProvidedServices
            .Select(service => (service.CapabilityId, definition.Manifest.Id))).ToDictionary(pair => pair.CapabilityId, pair => pair.Id);
        _services = new ScopedServiceRegistry(reserved);
    }
    public bool CoreBootstrapSucceeded { get { lock (_gate) return _coreSucceeded && !_shuttingDown &&
        _entries.Values.Where(entry => entry.Snapshot.Protected).All(entry => entry.Snapshot.State == PluginRuntimeState.Initialized); } }
    public IReadOnlyList<PluginRuntimeSnapshot> Snapshots
    {
        get { lock (_gate) return Array.AsReadOnly(_entries.Values.OrderBy(entry => entry.Definition.Manifest.Id.Value, StringComparer.Ordinal)
            .Select(entry => entry.Snapshot).ToArray()); }
    }
    public IReadOnlyList<PluginManifest> Declarations
    { get { lock (_gate) return Array.AsReadOnly(_entries.Values.Select(entry => entry.Definition.Manifest).ToArray()); } }
    /// <summary>Native composition identity/lifecycle check; no implementation or mutation authority is exported.</summary>
    public bool IsCurrentPlugin(PluginInstanceId instance)
    { lock (_gate) return !_shuttingDown && _entries.Values.Any(entry => entry.Snapshot.InstanceId == instance &&
        entry.Snapshot.State == PluginRuntimeState.Initialized && entry.Snapshot.Failure == null && entry.Resources?.State == ResourceScopeState.Active); }

    /// <summary>Native read-only actual, unambiguous publications. Static claims and plugin package versions are not contracts.</summary>
    public IReadOnlyList<ProvidedService> GetPublishedCapabilities()
    {
        lock (_gate) return _services.GetPublished(_entries.Values.Where(entry => IsCurrentPlugin(entry.Snapshot.InstanceId))
            .Select(entry => entry.Snapshot.InstanceId).ToHashSet());
    }

    public void RegisterExternal(HostPluginDefinition definition, bool activateAtStartup = false)
    {
        Validate(definition);
        lock (_gate)
        {
            if (_shuttingDown || _entries.Count >= 128 || _entries.ContainsKey(definition.Manifest.Id))
                throw new InvalidOperationException("Duplicate/protected identity or host no longer accepts registrations");
            if (activateAtStartup && _initialization != null) throw new InvalidOperationException("Startup selection is already frozen");
            if (_entries.Values.Where(entry => entry.Snapshot.Protected).Any(entry =>
                entry.Definition.Manifest.ProvidedServices.Select(service => service.CapabilityId)
                    .Intersect(definition.Manifest.ProvidedServices.Select(service => service.CapabilityId)).Any()))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            var entry = new Entry(definition, false, QueueSnapshotChanged);
            entry.ActivateAtStartup = activateAtStartup;
            if (_initialization != null && definition.Manifest.Roles.Contains(PluginRole.Transport))
                entry.Snapshot = entry.Snapshot with { State = PluginRuntimeState.PendingRestart };
            _entries.Add(definition.Manifest.Id, entry);
            QueueSnapshotChanged();
        }
    }

    public Task InitializeAsync()
    {
        lock (_gate)
        {
            if (_shuttingDown) return Task.FromException(new InvalidOperationException("Host is shutting down"));
            var core = _entries.Values.Where(entry => entry.Snapshot.Protected).ToArray();
            var startupPlugins = _entries.Values.Where(entry => !entry.Snapshot.Protected &&
                (entry.ActivateAtStartup || entry.Definition.Manifest.Roles.Contains(PluginRole.Transport))).ToArray();
            return _initialization ??= Task.Run(async () =>
            {
                var order = PluginDependencyGraph.Order(core.Select(entry => entry.Definition.Manifest));
                var selected = core.Select(entry => entry.Definition.Manifest).ToArray();
                if (selected.Any(manifest => PluginVersionCompatibility.Check(manifest, selected, PluginApiMetadata.Version).Count > 0))
                    throw new ServiceAccessException(PluginFailureCode.Incompatible);
                foreach (var id in order) await ActivateEntryAsync(_entries[id]).ConfigureAwait(false);
                lock (_gate) _coreSucceeded = true;
                IReadOnlyList<PluginId> externalOrder;
                try { externalOrder = PluginDependencyGraph.Order(core.Concat(startupPlugins).Select(entry => entry.Definition.Manifest)); }
                catch (PluginGraphException error)
                {
                    lock (_gate) foreach (var entry in startupPlugins) entry.Snapshot = entry.Snapshot with {
                        State = PluginRuntimeState.InitializeFailed, Failure = new(PluginFailureCode.DependencyMissing, error.Issue.ToString()) };
                    return; // Optional invalid selections cannot prevent healthy protected bootstrap.
                }
                foreach (var id in externalOrder)
                {
                    var entry = startupPlugins.SingleOrDefault(item => item.Definition.Manifest.Id == id);
                    if (entry == null) continue;
                    try { await ActivateEntryAsync(entry).ConfigureAwait(false); }
                    catch (Exception) { /* Its observable entry failure does not erase healthy core. */ }
                }
            });
        }
    }

    /// <summary>Host/package-manager control only. A live or incompletely released implementation is never replaced.</summary>
    public void ReplaceReleasedExternal(HostPluginDefinition definition)
    {
        Validate(definition);
        lock (_gate)
        {
            if (!_entries.TryGetValue(definition.Manifest.Id, out var old)) { RegisterExternal(definition); return; }
            if (_shuttingDown || old.Snapshot.Protected || old.Snapshot.State != PluginRuntimeState.Released ||
                old.Definition.Manifest.Roles.Contains(PluginRole.Transport) || definition.Manifest.Roles.Contains(PluginRole.Transport))
                throw new InvalidOperationException("Only a completely released external business implementation can be replaced");
            _entries.Remove(definition.Manifest.Id);
            try { RegisterExternal(definition); }
            catch { _entries.Add(definition.Manifest.Id, old); throw; }
            _activationOrder.RemoveAll(entry => entry == old);
        }
    }
    public void RemoveReleasedExternal(PluginId id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            if (entry.Snapshot.Protected || entry.Definition.Manifest.Roles.Contains(PluginRole.Transport) ||
                entry.Snapshot.State != PluginRuntimeState.Released)
                throw new InvalidOperationException("Protected/transport/live implementation cannot be removed");
            _entries.Remove(id); _activationOrder.RemoveAll(item => item == entry);
            QueueSnapshotChanged();
        }
    }

    public Task ActivateExternalAsync(PluginId id)
    {
        lock (_gate)
        {
            if (!_coreSucceeded || _shuttingDown || !_entries.TryGetValue(id, out var entry))
                return Task.FromException(new InvalidOperationException("Core bootstrap is unavailable"));
            if (entry.Snapshot.Protected || entry.Definition.Manifest.Roles.Contains(PluginRole.Transport))
                return Task.FromException(new InvalidOperationException("Core/transport implementation changes require restart"));
            return ActivateEntryAsync(entry);
        }
    }

    public BusinessInstanceController CreateBusiness(PluginId id, BusinessScope scope)
    {
        lock (_gate)
        {
            if (!_coreSucceeded || _shuttingDown || !_entries.TryGetValue(id, out var entry) ||
                entry.Snapshot.State != PluginRuntimeState.Initialized || entry.Implementation is not IBusinessPlugin plugin)
                throw new InvalidOperationException("Business implementation is not initialized");
            entry.Businesses.RemoveAll(item => item.Snapshot.State == BusinessInstanceState.Released);
            if (entry.Businesses.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            entry.BusinessFactory ??= new SerializedBusinessFactory(plugin);
            var loadInstance = entry.Snapshot.InstanceId;
            var controller = new BusinessInstanceController(entry.BusinessFactory, BusinessInstanceId.New(), scope,
                (request, resources) =>
                {
                    lock (_gate)
                    {
                        if (_shuttingDown || entry.Snapshot.State != PluginRuntimeState.Initialized ||
                            entry.Snapshot.InstanceId != loadInstance)
                            throw new InvalidOperationException("Business belongs to an inactive plugin load");
                        return _services.BindConsumer(entry.Definition.Manifest, loadInstance,
                            resources as OwnedResourceScope ?? throw new InvalidOperationException("Host-owned scope required"), request);
                    }
                });
            entry.Businesses.Add(controller);
            return controller;
        }
    }

    public Task DeactivateExternalAsync(PluginId id, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out entry!) || entry.Snapshot.Protected || entry.Definition.Manifest.Roles.Contains(PluginRole.Transport))
                return Task.FromException(new InvalidOperationException("Protected/transport implementation cannot be hot removed"));
            if (_entries.Values.Any(candidate => candidate != entry && candidate.Snapshot.State == PluginRuntimeState.Initialized &&
                (candidate.Definition.Manifest.PackageDependencies.Any(dependency => dependency.PluginId == id) ||
                 candidate.Definition.Manifest.ServiceDependencies.Any(dependency => entry.Definition.Manifest.ProvidedServices.Any(service => service.CapabilityId == dependency.CapabilityId)))))
                return Task.FromException(new InvalidOperationException("Active declared dependents still use this provider"));
            if (_services.HasHealthyConsumers(entry.Snapshot.InstanceId))
                return Task.FromException(new InvalidOperationException("Healthy service consumers still use this provider"));
        }
        var release = ReleaseEntryAsync(entry);
        return cancellationToken.CanBeCanceled ? release.WaitAsync(cancellationToken) : release;
    }

    public Task ShutdownAsync(CancellationToken cancellationToken)
    {
        Task shutdown;
        lock (_gate)
        {
            _shuttingDown = true;
            _shutdown ??= Task.Run(async () =>
            {
                Entry[] entries;
                lock (_gate) entries = _entries.Values.ToArray();
                var errors = new List<Exception>();
                foreach (var entry in entries)
                    try { entry.InitializationCancellation.Cancel(); }
                    catch (ObjectDisposedException) when (entry.Snapshot.State is PluginRuntimeState.Released or PluginRuntimeState.ReleaseFailed) { }
                    catch (Exception error) { errors.Add(error); }
                if (_initialization != null) { try { await _initialization.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); } }
                Entry[] order;
                lock (_gate) order = _activationOrder.AsEnumerable().Reverse().Concat(entries.Reverse()).Distinct().ToArray();
                foreach (var entry in order)
                    try { await ReleaseEntryAsync(entry).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                if (errors.Count > 0) throw new AggregateException(errors);
            });
            shutdown = _shutdown;
        }
        return cancellationToken.CanBeCanceled ? shutdown.WaitAsync(cancellationToken) : shutdown;
    }

    private Task ActivateEntryAsync(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Snapshot.State is PluginRuntimeState.Initialized or PluginRuntimeState.Initializing) return entry.Initialization!;
            if (_shuttingDown || entry.Snapshot.State is not PluginRuntimeState.Registered and not PluginRuntimeState.Released)
                return Task.FromException(new InvalidOperationException("Prior plugin lifecycle has not released successfully"));
            foreach (var dependency in entry.Definition.Manifest.PackageDependencies.Where(dependency => !dependency.Optional))
                if (!_entries.TryGetValue(dependency.PluginId, out var provider) || provider.Snapshot.State != PluginRuntimeState.Initialized)
                    return Task.FromException(new ServiceAccessException(PluginFailureCode.DependencyMissing));
            var available = _entries.Values.Where(item => item.Snapshot.State == PluginRuntimeState.Initialized).Select(item => item.Definition.Manifest).ToArray();
            if (PluginVersionCompatibility.Check(entry.Definition.Manifest, available, PluginApiMetadata.Version).Count > 0)
                return Task.FromException(new ServiceAccessException(PluginFailureCode.Incompatible));
            entry.Resources = new OwnedResourceScope();
            entry.InitializationCancellation.Dispose();
            entry.InitializationCancellation = new CancellationTokenSource();
            entry.Implementation = null; entry.BusinessFactory = null; entry.Businesses.Clear(); entry.ConstructionAttempted = false;
            entry.ReleaseImplementation = null; entry.Release = null;
            entry.Snapshot = entry.Snapshot with { InstanceId = PluginInstanceId.New(), State = PluginRuntimeState.Initializing, Failure = null };
            var resources = entry.Resources;
            var instanceId = entry.Snapshot.InstanceId;
            resources.WorkFaulted += error => PluginWorkFailed(entry, resources, instanceId, error);
            return entry.Initialization = Task.Run(async () =>
            {
                try
                {
                    entry.InitializationCancellation.Token.ThrowIfCancellationRequested();
                    lock (_gate) entry.ConstructionAttempted = true;
                    var plugin = entry.Definition.Create() ?? throw new InvalidDataException("No plugin implementation");
                    lock (_gate) entry.Implementation = plugin;
                    if (entry.Definition.Manifest.Roles.Contains(PluginRole.Transport) && plugin is not ITransport)
                        throw new InvalidDataException("Transport role lacks ITransport contract");
                    var context = new PluginContext(entry.Definition.Manifest.Id, entry.Snapshot.InstanceId,
                        _services.BindConsumer(entry.Definition.Manifest, entry.Snapshot.InstanceId, entry.Resources), entry.Resources);
                    await plugin.InitializeAsync(context, entry.InitializationCancellation.Token).ConfigureAwait(false);
                    entry.InitializationCancellation.Token.ThrowIfCancellationRequested();
                    if (plugin is IServicePlugin servicePlugin) servicePlugin.RegisterServices(
                        _services.BindPublisher(entry.Definition.Manifest, entry.Snapshot.InstanceId, entry.Resources));
                    if (entry.Definition.Manifest.ProvidedServices.Count > 0 && plugin is not IServicePlugin)
                        throw new InvalidDataException("Declared services were not implemented");
                    if (entry.Definition.Manifest.ProvidedServices.Any(service => !_services.HasPublished(entry.Snapshot.InstanceId, service.CapabilityId)))
                        throw new InvalidDataException("Declared service export is missing");
                    if (entry.Definition.AttachNative != null)
                        await entry.Definition.AttachNative(plugin, context, entry.InitializationCancellation.Token).ConfigureAwait(false);
                    entry.InitializationCancellation.Token.ThrowIfCancellationRequested();
                    lock (_gate)
                    {
                        if (_shuttingDown || entry.Snapshot.State != PluginRuntimeState.Initializing)
                            throw new OperationCanceledException(entry.InitializationCancellation.Token);
                        entry.Snapshot = entry.Snapshot with { State = PluginRuntimeState.Initialized };
                        _activationOrder.Add(entry);
                    }
                }
                catch (Exception error)
                {
                    var failures = await CleanupAsync(entry).ConfigureAwait(false);
                    lock (_gate) entry.Snapshot = entry.Snapshot with
                    {
                        State = failures.Count == 0 ? PluginRuntimeState.InitializeFailed : PluginRuntimeState.ReleaseFailed,
                        Failure = new(failures.Count == 0 ? PluginFailureCode.InternalFailure : PluginFailureCode.CleanupIncomplete, error.GetType().Name),
                    };
                    if (failures.Count > 0) throw new AggregateException(new[] { error }.Concat(failures));
                    throw;
                }
            });
        }
    }

    private Task ReleaseEntryAsync(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Release != null) return entry.Release;
            if (entry.Resources == null) { entry.Snapshot = entry.Snapshot with { State = PluginRuntimeState.Released }; return entry.Release = Task.CompletedTask; }
            entry.Snapshot = entry.Snapshot with { State = PluginRuntimeState.Releasing };
            return entry.Release = Task.Run(async () =>
            {
                var errors = new List<Exception>();
                try { entry.InitializationCancellation.Cancel(); } catch (Exception error) { errors.Add(error); }
                try { await entry.Resources.RequestStopAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                try { if (entry.Initialization != null) await entry.Initialization.ConfigureAwait(false); } catch (Exception) { }
                errors.AddRange(await CleanupAsync(entry).ConfigureAwait(false));
                if (errors.Count == 0 && entry.Definition.ReleaseCode != null)
                    try { await entry.Definition.ReleaseCode(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                entry.InitializationCancellation.Dispose();
                lock (_gate)
                {
                    if (errors.Count == 0)
                    {
                        entry.Implementation = null;
                        entry.BusinessFactory = null;
                        entry.Businesses.Clear();
                        entry.ReleaseImplementation = null;
                        entry.Initialization = null;
                        entry.Resources = null;
                        _activationOrder.Remove(entry);
                    }
                    entry.Snapshot = entry.Snapshot with { State = errors.Count == 0 ? PluginRuntimeState.Released : PluginRuntimeState.ReleaseFailed,
                        Failure = errors.Count == 0 ? entry.Snapshot.Failure : new(PluginFailureCode.CleanupIncomplete, "Owned plugin cleanup failed") };
                }
                if (errors.Count > 0) throw new AggregateException(errors);
            });
        }
    }

    private async Task<List<Exception>> CleanupAsync(Entry entry)
    {
        var errors = new List<Exception>();
        try { await entry.Resources!.RequestStopAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        BusinessInstanceController[] businesses;
        lock (_gate) businesses = entry.Businesses.ToArray();
        foreach (var business in businesses)
            try { await business.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        if (errors.Count > 0) return errors; // Do not release implementation/code while owned work is unconfirmed.
        Task release;
        lock (_gate) release = entry.ReleaseImplementation ??= entry.Implementation == null ? Task.CompletedTask :
            Task.Run(() => entry.Definition.ReleaseImplementation?.Invoke(CancellationToken.None) ?? entry.Implementation.ReleaseAsync(CancellationToken.None));
        try { await release.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { await entry.Resources!.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        if (entry.ConstructionAttempted && entry.Implementation == null)
            errors.Add(new InvalidOperationException("Constructor failed before an owned implementation could be tracked; cleanup is unconfirmed"));
        return errors;
    }

    private void PluginWorkFailed(Entry entry, OwnedResourceScope resources, PluginInstanceId instanceId, Exception error)
    {
        lock (_gate)
        {
            if (entry.Resources != resources || entry.Snapshot.InstanceId != instanceId ||
                entry.Snapshot.State is not PluginRuntimeState.Initializing and not PluginRuntimeState.Initialized) return;
            entry.Snapshot = entry.Snapshot with { Failure = new(PluginFailureCode.InternalFailure, error.GetType().Name) };
            if (entry.Snapshot.Protected) _coreSucceeded = false;
        }
        _services.RevokeProvider(instanceId);
        entry.FaultObservation = ReleaseEntryAsync(entry).ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void Validate(HostPluginDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(definition.Create);
        if (PluginManifestValidator.CheckShape(definition.Manifest).Count > 0) throw new InvalidDataException("Invalid static plugin declaration");
        if (definition.Manifest.Roles.Any(role => role is PluginRole.DataPipeline or PluginRole.Policy or PluginRole.ExternalBridge))
            throw new InvalidDataException("Reserved plugin role is not enabled in this runtime");
    }
    private sealed record PluginContext(PluginId PluginId, PluginInstanceId InstanceId,
        IServiceResolver Services, IResourceScope Resources) : IPluginContext;
    private void QueueSnapshotChanged()
    {
        if (Interlocked.Exchange(ref _notificationQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _notificationQueued, 0);
            foreach (var subscriber in SnapshotChanged?.GetInvocationList() ?? [])
                try { ((Action)subscriber)(); } catch (Exception) { /* An observer never owns lifecycle success. */ }
        });
    }
    private sealed class Entry(HostPluginDefinition definition, bool protectedCore, Action changed)
    {
        internal HostPluginDefinition Definition { get; } = definition;
        private PluginRuntimeSnapshot _snapshot = new(definition.Manifest.Id, default, protectedCore, PluginRuntimeState.Registered, null);
        internal PluginRuntimeSnapshot Snapshot { get => _snapshot; set { _snapshot = value; changed(); } }
        internal OwnedResourceScope? Resources;
        internal IPlugin? Implementation;
        internal bool ConstructionAttempted;
        internal bool ActivateAtStartup;
        internal IBusinessPlugin? BusinessFactory;
        internal CancellationTokenSource InitializationCancellation = new();
        internal Task? Initialization, ReleaseImplementation, Release, FaultObservation;
        internal List<BusinessInstanceController> Businesses { get; } = [];
    }

    // Serialize only this implementation's synchronous factory; no global lifecycle lock is held.
    private sealed class SerializedBusinessFactory(IBusinessPlugin implementation) : IBusinessPlugin
    {
        private readonly object _factoryGate = new();
        public IBusinessInstance CreateInstance(IBusinessContext context)
        { lock (_factoryGate) return implementation.CreateInstance(context); }
    }
}
