using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Runtime;
using MoDi.Sessions;

namespace MoDi.Desktop.Composition;

/// <summary>Trusted public UI control over real host-created business instances. Per-entry cleanup owns
/// only that controller and Channel reservation. It never closes a shared Session or transport.</summary>
internal sealed class BusinessInstancesPlugin(Func<PluginRuntimeHost> host, SessionDirectoryPlugin sessions,
    BusinessChannelServicesPlugin channels, Func<PluginId, bool> requiresNativeProfile) : IPlugin, IBusinessInstanceCommands
{
    internal static PluginManifest Declaration => new() { Id = PluginId.Parse("core.business-instances"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.23",
        Roles = [PluginRole.CoreService], PackageDependencies = [new(PluginId.Parse("core.sessions"), "*"), new(PluginId.Parse("core.channels"), "*")] };
    private readonly object _gate = new();
    private readonly Dictionary<BusinessInstanceId, Entry> _entries = [];
    private readonly Dictionary<BusinessInstanceRequest, BusinessInstanceSnapshot> _history = [];
    private IResourceScope? _resources; private IOwnedWork? _monitor; private bool _closing; private Task? _shutdown;
    public IReadOnlyList<BusinessInstanceSnapshot> GetSnapshots() { lock (_gate) return Array.AsReadOnly(_entries.Values.Select(item => item.Controller.Snapshot).Concat(_history.Values).ToArray()); }
    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); _resources = context.Resources; context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        _monitor = context.Resources.Run(async owned => {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(owned).ConfigureAwait(false)) {
                Entry[] entries; lock (_gate) entries = _entries.Values.ToArray();
                foreach (var entry in entries) if (!host().IsCurrentPlugin(entry.Owner) || entry.Controller.Snapshot.State is BusinessInstanceState.Released or BusinessInstanceState.StartFailed || entry.Session != null && entry.Session.GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
                    try { await StopEntry(entry).ConfigureAwait(false); } catch (Exception) { /* Retained entry has authoritative cleanup failure; no replacement is started. */ }
            }
        }); return Task.CompletedTask;
    }
    public async Task<BusinessInstanceRequest> PrepareAsync(PluginId plugin, SessionId? session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Entry? created = null; IChildResourceScope? child = null;
        try {
            lock (_gate) {
                if (_closing || _resources == null || _entries.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
                if (requiresNativeProfile(plugin)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                var root = host(); var declaration = root.Declarations.SingleOrDefault(item => item.Id == plugin);
                var identity = root.Snapshots.SingleOrDefault(item => item.Id == plugin && item.State == PluginRuntimeState.Initialized);
                if (identity == null || declaration == null || !declaration.Roles.Contains(PluginRole.Business)) throw new ServiceAccessException(PluginFailureCode.Unavailable);
                ProtocolSessionOwner? peer = session is { } id ? sessions.FindAuthenticatedSession(id) : null;
                if (peer != null && declaration.RemoteRequirements.Any(requirement => peer.GetSnapshot().PeerCapabilities.Count(cap => cap.CapabilityId == requirement.CapabilityId && MoDi.Plugin.Hosting.PluginVersionRange.Matches(requirement.ContractRange, cap.ContractVersion)) != 1))
                    throw new ServiceAccessException(PluginFailureCode.DependencyMissing);
                child = _resources.CreateChild();
                var controller = root.CreateBusiness(plugin, peer == null ? BusinessScope.Local : BusinessScope.ForPeer(peer.GetSnapshot().Binding.ExpectedPeer));
                created = new(controller, child, identity.InstanceId, peer); _entries.Add(created.Request.Id, created);
                if (peer != null) {
                    var binding = channels.Bind(identity.InstanceId, created.Request, peer);
                    child.Resources.Defer(() => { binding.Dispose(); return ValueTask.CompletedTask; });
                }
                child.Resources.Defer(() => new ValueTask(controller.ReleaseAsync(default)));
                return created.Request;
            }
        } catch (Exception preparing) {
            try { if (created != null) await StopEntry(created).ConfigureAwait(false); else if (child != null) await child.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(preparing, cleanup); }
            throw;
        }
    }
    public async Task<BusinessInstanceSnapshot> StartAsync(BusinessInstanceRequest request, CancellationToken token)
    {
        Entry entry; Task operation;
        lock (_gate) {
            entry = Require(request);
            if (entry.Stop != null || !host().IsCurrentPlugin(entry.Owner) || entry.Session != null && entry.Session.GetSnapshot().Phase != ProtocolSessionPhase.Authenticated)
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            entry.Start ??= entry.Resources.Resources.Run(async owned => { owned.ThrowIfCancellationRequested(); await entry.Controller.StartAsync().ConfigureAwait(false); });
            operation = entry.Start.Completion;
        }
        if (token.CanBeCanceled) await operation.WaitAsync(token).ConfigureAwait(false); else await operation.ConfigureAwait(false);
        return entry.Controller.Snapshot;
    }
    public async Task<BusinessInstanceSnapshot> StopAsync(BusinessInstanceRequest request, CancellationToken token)
    {
        Entry? entry;
        lock (_gate) {
            if (_history.TryGetValue(request, out var finished)) return finished;
            entry = Require(request);
        }
        var cleanup = StopEntry(entry);
        if (token.CanBeCanceled) await cleanup.WaitAsync(token).ConfigureAwait(false); else await cleanup.ConfigureAwait(false);
        return entry.Controller.Snapshot;
    }
    private Entry Require(BusinessInstanceRequest request) => !_closing && _entries.TryGetValue(request.Id, out var entry) && entry.Request == request
        ? entry : throw new ServiceAccessException(PluginFailureCode.Unauthorized);
    private Task StopEntry(Entry entry)
    {
        lock (_gate) return entry.Stop ??= Task.Run(async () => {
            entry.Start?.RequestCancel();
            await entry.Controller.ReleaseAsync(default).ConfigureAwait(false);
            await entry.Resources.DisposeAsync().ConfigureAwait(false);
            lock (_gate) {
                _entries.Remove(entry.Request.Id); _history[entry.Request] = entry.Controller.Snapshot;
                while (_history.Count > 64) _history.Remove(_history.Keys.First());
            }
        });
    }
    public Task ReleaseAsync(CancellationToken token)
    {
        Task cleanup; lock (_gate) {
            _closing = true; _monitor?.RequestCancel();
            cleanup = _shutdown ??= Task.Run(async () => {
                Entry[] entries; lock (_gate) entries = _entries.Values.ToArray();
                var failures = new List<Exception>();
                foreach (var entry in entries) try { await StopEntry(entry).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                if (_monitor != null) try { await _monitor.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { }
                if (failures.Count != 0) throw new AggregateException("Business instance cleanup incomplete", failures);
            });
        }
        return token.CanBeCanceled ? cleanup.WaitAsync(token) : cleanup;
    }
    private sealed class Entry(BusinessInstanceController controller, IChildResourceScope resources, PluginInstanceId owner, ProtocolSessionOwner? session)
    {
        internal BusinessInstanceController Controller { get; } = controller;
        internal IChildResourceScope Resources { get; } = resources;
        internal PluginInstanceId Owner { get; } = owner;
        internal ProtocolSessionOwner? Session { get; } = session;
        internal BusinessInstanceRequest Request { get; } = new(controller.Snapshot.Id, controller.Snapshot.Scope, controller.Snapshot.Generation);
        internal IOwnedWork? Start; internal Task? Stop;
    }
}
