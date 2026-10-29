using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;

namespace MoDi.Sessions;

/// <summary>Core composition exports caller-scoped activity, never transport or session mutation authority.</summary>
public sealed class SessionDirectoryPlugin(SessionRegistry sessions, ConnectionLeasePool connections) : IPlugin, IServicePlugin
{
    private readonly object _gate = new();
    private Task? _stop;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("core.sessions"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.4",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(CapabilityId.Parse("session.directory"), "0.1.0"), new(CapabilityId.Parse("session.updates"), "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); context.Resources.Defer(() => new ValueTask(StopAsync())); return Task.CompletedTask;
    }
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
            sessions.RequestStop(); await connections.CloseAsync(CancellationToken.None).ConfigureAwait(false); sessions.CompleteStop();
        });
    }
}
