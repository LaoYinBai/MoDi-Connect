using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Plugin.Hosting;

/// <summary>Application-side companion exchange. The approved protocol owns wire/identity; the existing
/// manager owns consent/install. Each route is owned by one authenticated Session resource scope.</summary>
public sealed class PluginCompanionExchange(PluginCompanionCoordinator manager, Func<ProtocolSessionBinding, bool> authenticated,
    TimeSpan? pollInterval = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<ProtocolSessionBinding, Route> _routes = [];
    private readonly TimeSpan _poll = pollInterval ?? TimeSpan.FromSeconds(1);
    private bool _closing;
    public async Task AttachAsync(ProtocolSessionBinding binding, IProtocolCompanionSession protocol, IResourceScope resources)
    {
        if (protocol.Binding != binding || !authenticated(binding) || _poll <= TimeSpan.Zero || _poll > TimeSpan.FromMinutes(1)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        Route route;
        lock (_gate)
        {
            if (_closing || _routes.Count >= 128 || _routes.ContainsKey(binding)) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            route = new(binding, protocol, resources.CreateChild()); _routes.Add(binding, route);
        }
        try
        {
            resources.Defer(() => new ValueTask(CloseRouteAsync(binding)));
            route.Scope.Resources.Run(token => ReceiveAsync(route, token));
            route.Scope.Resources.Run(token => PublishChangesAsync(route, token));
        }
        catch { await CloseRouteAsync(binding).ConfigureAwait(false); throw; }
    }
    private bool Current(Route route) { bool available; lock (_gate) available = !_closing && !route.Closing && route.Failure == null; return available && authenticated(route.Binding); }
    private Route Require(ProtocolSessionBinding binding)
    { Route? route; lock (_gate) _routes.TryGetValue(binding, out route); return route != null && Current(route) ? route : throw new ServiceAccessException(PluginFailureCode.Unavailable); }
    private void Failed(Route route, Exception error) { lock (_gate) route.Failure = error.GetType().Name; }
    public string? GetFailure(ProtocolSessionBinding binding) { lock (_gate) return _routes.TryGetValue(binding, out var route) ? route.Failure : null; }
    private async Task ReceiveAsync(Route route, CancellationToken token)
    {
        try
        {
            await foreach (var message in route.Protocol.ReceiveEventsAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                if (!Current(route)) return;
                if (message.Binding != route.Binding) throw new InvalidDataException("Foreign companion binding");
                switch (message)
                {
                    case ProtocolCompanionRequest request:
                        Validate(request);
                        await manager.ReceiveAsync(request.RequestId, route.Binding, request.PluginId, request.Source, request.Requirements, token).ConfigureAwait(false);
                        break;
                    case ProtocolCompanionDecision decision:
                        if (!Enum.IsDefined(decision.Phase)) throw new InvalidDataException("Unknown companion state");
                        lock (_gate)
                        {
                            if (!route.Outgoing.ContainsKey(decision.RequestId)) throw new InvalidDataException("Uncorrelated companion decision");
                            route.Remote[decision.RequestId] = decision;
                        }
                        break;
                    default: throw new InvalidDataException("Unknown companion event");
                }
            }
            if (Current(route)) Failed(route, new EndOfStreamException("Companion stream ended"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Failed(route, error); }
    }
    private async Task PublishChangesAsync(Route route, CancellationToken token)
    {
        try
        {
            while (Current(route))
            {
                foreach (var snapshot in await manager.GetSnapshotsAsync(token).ConfigureAwait(false))
                {
                    if (snapshot.Binding != route.Binding) continue;
                    bool changed; lock (_gate) changed = !route.Sent.TryGetValue(snapshot.RequestId, out var phase) || phase != snapshot.Phase;
                    if (!changed) continue;
                    await route.Send.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        if (!Current(route)) return;
                        await route.Protocol.SendDecisionAsync(new(route.Binding, snapshot.RequestId, snapshot.Phase), token).ConfigureAwait(false);
                        lock (_gate) route.Sent[snapshot.RequestId] = snapshot.Phase;
                    }
                    finally { route.Send.Release(); }
                }
                await Task.Delay(_poll, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Failed(route, error); }
    }
    private static void Validate(ProtocolCompanionRequest request)
    {
        var source = PluginSource.Parse(request.Source);
        if (source.Kind == PluginSourceKind.LocalFile || request.RequestId == Guid.Empty || !PluginId.TryParse(request.PluginId.Value, out _) ||
            request.Requirements.Count is 0 or > 32 || request.Requirements.Any(item => item.CompanionPlugin != request.PluginId ||
            !CapabilityId.TryParse(item.CapabilityId.Value, out _) || !PluginVersionRange.IsValidRange(item.ContractRange))) throw new InvalidDataException("Invalid companion proposal");
    }
    public async Task SendRequestAsync(ProtocolCompanionRequest request, CancellationToken token)
    {
        Validate(request); var route = Require(request.Binding);
        var captured = request with { Source = PluginSource.Parse(request.Source).Identity, Requirements = Array.AsReadOnly(request.Requirements.ToArray()) };
        lock (_gate)
        {
            if (route.Outgoing.ContainsKey(request.RequestId) || route.Outgoing.Count >= 32) throw new InvalidOperationException("Duplicate or exhausted request scope");
            route.Outgoing.Add(request.RequestId, captured); // Retain ID even on ambiguous send failure; never silently replay it.
        }
        await using var call = route.Scope.Resources.CreateChild(); Exception? failure = null;
        var work = call.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            try
            {
                await route.Send.WaitAsync(linked.Token).ConfigureAwait(false);
                try { _ = Require(request.Binding); await route.Protocol.SendRequestAsync(captured, linked.Token).ConfigureAwait(false); }
                finally { route.Send.Release(); }
            }
            catch (Exception error) { failure = error; }
        });
        await work.Completion.ConfigureAwait(false);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    public IReadOnlyList<ProtocolCompanionDecision> GetRemoteDecisions(ProtocolSessionBinding binding)
    { var route = Require(binding); lock (_gate) return Array.AsReadOnly(route.Remote.Values.ToArray()); }
    public Task CloseRouteAsync(ProtocolSessionBinding binding)
    {
        lock (_gate)
        {
            if (!_routes.TryGetValue(binding, out var route)) return Task.CompletedTask;
            route.Closing = true;
            return route.Stop ??= Task.Run(async () => {
                await route.Scope.DisposeAsync().ConfigureAwait(false);
                lock (_gate) if (_routes.TryGetValue(binding, out var current) && current == route) _routes.Remove(binding);
            });
        }
    }
    public async Task CloseAsync()
    {
        ProtocolSessionBinding[] bindings; lock (_gate) { _closing = true; bindings = _routes.Keys.ToArray(); }
        await Task.WhenAll(bindings.Select(CloseRouteAsync)).ConfigureAwait(false);
    }
    private sealed class Route(ProtocolSessionBinding binding, IProtocolCompanionSession protocol, IChildResourceScope scope)
    {
        internal ProtocolSessionBinding Binding { get; } = binding;
        internal IProtocolCompanionSession Protocol { get; } = protocol;
        internal IChildResourceScope Scope { get; } = scope;
        internal SemaphoreSlim Send { get; } = new(1, 1);
        internal Dictionary<Guid, ProtocolCompanionRequest> Outgoing { get; } = [];
        internal Dictionary<Guid, ProtocolCompanionDecision> Remote { get; } = [];
        internal Dictionary<Guid, PluginCompanionPhase> Sent { get; } = [];
        internal bool Closing; internal string? Failure; internal Task? Stop;
    }
}
