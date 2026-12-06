using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;

/// <summary>Core composition exports caller-scoped activity, never transport or session mutation authority.</summary>
public sealed partial class SessionDirectoryPlugin(SessionRegistry sessions, ConnectionLeasePool connections, IProtocolControl? protocol = null,
    Func<PluginInstanceId>? protocolOwner = null, Func<ProtocolSessionBinding, CancellationToken, Task>? revokeCompanions = null,
    Func<ProtocolSessionOwner, IResourceScope, CancellationToken, Task>? sessionAuthenticated = null) : IPlugin, IServicePlugin
{
    private readonly object _gate = new();
    private Task? _stop;
    private CoreSessionLifecycle? _lifecycle;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("core.sessions"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.12",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(CapabilityId.Parse("session.directory"), "0.1.0"), new(CapabilityId.Parse("session.updates"), "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if ((protocol == null) != (protocolOwner == null)) throw new ArgumentException("Incomplete native protocol composition");
        context.Resources.Defer(() => new ValueTask(StopAsync()));
        if (protocol != null) _lifecycle = new(sessions, protocol, protocolOwner!, revokeCompanions ?? ((_, _) => Task.CompletedTask), context, sessionAuthenticated);
        return Task.CompletedTask;
    }
    /// <summary>Native confirmed-target/listener dispatcher only; never offered by the read-only directory service.</summary>
    public Task<ProtocolSessionOwner> OpenRegisteredConnectionAsync(ConnectionLeasePool.ConnectionOwner connection, PeerId peer, CancellationToken token) =>
        (_lifecycle ?? throw new ServiceAccessException(PluginFailureCode.Unavailable)).OpenAsync(connection, peer, token);
    /// <summary>Native admitted-business broker only; callers cannot mint Session authority from IDs.</summary>
    public ProtocolSessionOwner FindAuthenticatedSession(SessionId id) =>
        (_lifecycle ?? throw new ServiceAccessException(PluginFailureCode.Unavailable)).FindAuthenticated(id);
    public IReadOnlyList<ProtocolSessionOwner> GetActiveSessionOwners() =>
        _lifecycle?.GetSessionOwners() ?? [];
    public Task<bool> CloseIdleSessionAsync(SessionId id, CancellationToken token) =>
        (_lifecycle ?? throw new ServiceAccessException(PluginFailureCode.Unavailable)).CloseIdleAsync(id, token);
    public Task<bool> CloseSessionAsync(SessionId id, CancellationToken token) =>
        (_lifecycle ?? throw new ServiceAccessException(PluginFailureCode.Unavailable)).CloseSessionAsync(id, token);
    public IReadOnlyList<ProtocolSessionSnapshot> GetProtocolSessions() => _lifecycle?.GetSnapshots() ?? [];
    public Task ReapClosedSessionsAsync(CancellationToken token) => _lifecycle?.ReapAsync(token) ?? Task.CompletedTask;
    public void RegisterServices(IServicePublisher publisher)
    {
        publisher.Publish<ISessionDirectory>(CapabilityId.Parse("session.directory"), context => sessions.CreateView(context.InstanceId));
        publisher.Publish<ISessionUpdates>(CapabilityId.Parse("session.updates"), context => sessions.CreateUpdatesView(context.InstanceId,
            (context as IServiceBindingContext ?? throw new ServiceAccessException(PluginFailureCode.Incompatible)).Resources));
    }
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        var stop = StopAsync(); return cancellationToken.CanBeCanceled ? stop.WaitAsync(cancellationToken) : stop;
    }
    private Task StopAsync()
    {
        lock (_gate) return _stop ??= Task.Run(async () =>
        {
            var failures = new List<Exception>();
            if (_lifecycle != null) try { await _lifecycle.StopAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            sessions.RequestStop();
            try { await connections.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { sessions.CompleteStop(); } catch (Exception error) { failures.Add(error); }
            if (failures.Count > 0) throw new AggregateException(failures);
        });
    }
}
