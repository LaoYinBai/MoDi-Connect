using System;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Runtime;
using MoDi.Sessions;

namespace MoDi.Desktop.Composition;

/// <summary>Single-active product policy, outside minimal Runtime. Prepare creates an exact Session reservation;
/// Start may await native permission/FGS preparation. Stop releases only this intent/business, never the Session.</summary>
internal sealed class ProductBusinessPlugin(Func<PluginRuntimeHost> getHost, BusinessChannelServicesPlugin channels,
    PluginId business, Func<BusinessInstanceRequest, IResourceScope, CancellationToken, Task>? prepareNative = null) : IPlugin
{
    private readonly object _gate = new();
    private IResourceScope? _resources; private IOwnedWork? _monitor; private Entry? _current;
    private bool _closing; private Task? _shutdown;
    private BusinessInstanceSnapshot? _last; private PluginFailure? _failure;
    internal static PluginManifest Declaration(PluginId business) => new() {
        Id = PluginId.Parse("builtin.audio.client"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.20",
        Roles = [PluginRole.CoreService], PackageDependencies = [new(business, "*"), new(PluginId.Parse("core.channels"), "*")]
    };
    internal BusinessInstanceSnapshot? Snapshot { get { lock (_gate) return _current?.Controller.Snapshot ?? _last; } }
    internal PluginFailure? Failure { get { lock (_gate) return _failure; } }
    internal BusinessInstanceRequest? Prepared { get { lock (_gate) return _current?.Request; } }
    public Task InitializeAsync(IPluginContext context, CancellationToken token) {
        token.ThrowIfCancellationRequested(); _resources = context.Resources;
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        _monitor = context.Resources.Run(async owned => {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(owned).ConfigureAwait(false)) {
                Entry? entry; lock (_gate) entry = _current;
                if (entry == null || entry.Stop != null) continue;
                if (entry.Session.GetSnapshot().Phase != ProtocolSessionPhase.Authenticated || entry.OpeningFailure != null ||
                    entry.Controller.Snapshot.State is BusinessInstanceState.StartFailed or BusinessInstanceState.StopFailed) {
                    lock (_gate) _failure ??= new(PluginFailureCode.Unavailable, "Product business or Session ended");
                    try { await StopEntry(entry).ConfigureAwait(false); } catch (Exception error) { lock (_gate) _failure = new(PluginFailureCode.CleanupIncomplete, error.GetType().Name); }
                }
            }
        });
        return Task.CompletedTask;
    }
    internal async Task<BusinessInstanceRequest> PrepareAsync(ProtocolSessionOwner session) {
        Entry? created = null;
        IChildResourceScope? scope = null;
        try {
            lock (_gate) {
                if (_closing || _resources == null || _current != null) throw new ServiceAccessException(PluginFailureCode.Unavailable);
                var state = session.GetSnapshot();
                if (state.Phase != ProtocolSessionPhase.Authenticated) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                var host = getHost();
                var manifest = System.Linq.Enumerable.Single(host.Declarations, item => item.Id == business);
                if (!System.Linq.Enumerable.All(manifest.RemoteRequirements, requirement => System.Linq.Enumerable.Count(state.PeerCapabilities, item =>
                    item.CapabilityId == requirement.CapabilityId && MoDi.Plugin.Hosting.PluginVersionRange.Matches(requirement.ContractRange, item.ContractVersion)) == 1))
                    throw new ServiceAccessException(PluginFailureCode.DependencyMissing);
                scope = _resources.CreateChild();
                    var controller = host.CreateBusiness(business, BusinessScope.ForPeer(state.Binding.ExpectedPeer));
                    var entry = created = new(controller, session, scope); _current = created; _failure = null;
                    var owner = System.Linq.Enumerable.Single(host.Snapshots, item => item.Id == business).InstanceId;
                    entry.Binding = channels.Bind(owner, entry.Request, session);
                    scope.Resources.Defer(() => { entry.Binding?.Dispose(); return ValueTask.CompletedTask; });
                    scope.Resources.Defer(() => new ValueTask(controller.ReleaseAsync(default)));
                    return created.Request;
            }
        } catch (Exception opening) {
            try {
                if (created != null) await StopEntry(created).ConfigureAwait(false);
                else if (scope != null) await scope.DisposeAsync().ConfigureAwait(false);
            } catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
    }
    internal Task StartPreparedAsync(BusinessInstanceRequest request, CancellationToken token) {
        Task operation;
        lock (_gate) {
            if (_closing || _current is not { } entry || entry.Request != request || entry.Stop != null) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            entry.Opening ??= entry.Scope.Resources.Run(async owned => {
                try {
                    if (entry.Session.GetSnapshot().Phase != ProtocolSessionPhase.Authenticated) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    if (prepareNative != null) await prepareNative(request, entry.Scope.Resources, owned).ConfigureAwait(false);
                    owned.ThrowIfCancellationRequested();
                    await entry.Controller.StartAsync().ConfigureAwait(false);
                    owned.ThrowIfCancellationRequested();
                } catch (Exception error) { entry.OpeningFailure = error; throw; }
            });
            operation = entry.Opening.Completion;
        }
        return token.CanBeCanceled ? operation.WaitAsync(token) : operation;
    }
    internal Task StopPreparedAsync(BusinessInstanceRequest request, CancellationToken token) {
        Entry? entry; lock (_gate) entry = _current is { } current && current.Request == request ? current : null;
        var operation = entry == null ? Task.CompletedTask : StopEntry(entry);
        return token.CanBeCanceled ? operation.WaitAsync(token) : operation;
    }
    internal Task StopAsync(CancellationToken token) {
        Entry? entry; lock (_gate) entry = _current;
        var operation = entry == null ? Task.CompletedTask : StopEntry(entry);
        return token.CanBeCanceled ? operation.WaitAsync(token) : operation;
    }
    private Task StopEntry(Entry entry) {
        lock (_gate) return entry.Stop ??= Task.Run(async () => {
            try {
            entry.Opening?.RequestCancel(); // Cancel permission/native preparation first.
            await entry.Controller.ReleaseAsync(default).ConfigureAwait(false); // Cancels/joins actual business Start/Stop.
            await entry.Scope.DisposeAsync().ConfigureAwait(false); // FGS/permission intent resources only after capture stops.
            entry.Binding?.Dispose();
            lock (_gate) { _last = entry.Controller.Snapshot; if (ReferenceEquals(_current, entry)) _current = null; }
            } catch (Exception error) { lock (_gate) _failure = new(PluginFailureCode.CleanupIncomplete, "product-business:" + error.GetType().Name); throw; }
        });
    }
    public Task ReleaseAsync(CancellationToken token) {
        Task operation;
        lock (_gate) {
            _closing = true;
            operation = _shutdown ??= Task.Run(async () => {
                _monitor?.RequestCancel();
                await StopAsync(default).ConfigureAwait(false);
                if (_monitor != null) try { await _monitor.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { }
            });
        }
        return token.CanBeCanceled ? operation.WaitAsync(token) : operation;
    }
    private sealed class Entry(BusinessInstanceController controller, ProtocolSessionOwner session, IChildResourceScope scope) {
        internal BusinessInstanceController Controller { get; } = controller;
        internal ProtocolSessionOwner Session { get; } = session;
        internal IChildResourceScope Scope { get; } = scope;
        internal BusinessInstanceRequest Request { get; } = new(controller.Snapshot.Id, controller.Snapshot.Scope, controller.Snapshot.Generation);
        internal IDisposable? Binding; internal IOwnedWork? Opening; internal volatile Exception? OpeningFailure; internal Task? Stop;
    }
}
