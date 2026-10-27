using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Peers;

/// <summary>Builtin core service; protection is granted by host composition, never this class's role claim.</summary>
public sealed class PeerDirectoryPlugin(PeerDirectory directory) : IPlugin, IServicePlugin
{
    private IOwnedWork? _expiry;
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("core.peers"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.3",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(CapabilityId.Parse("peer.directory"), "0.1.0"),
            new(CapabilityId.Parse("peer.updates"), "0.1.0"), new(CapabilityId.Parse("peer.targets"), "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Resources.Defer(() => { directory.Close(); return ValueTask.CompletedTask; });
        _expiry = context.Resources.Run(async token =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) directory.ExpireObservations();
        });
        return Task.CompletedTask;
    }
    public void RegisterServices(IServicePublisher publisher)
    {
        publisher.Publish<IPeerDirectory>(CapabilityId.Parse("peer.directory"), context => directory.CreateView(context.InstanceId));
        publisher.Publish<IPeerUpdates>(CapabilityId.Parse("peer.updates"), context => directory.CreateUpdatesView(context.InstanceId,
            (context as IServiceBindingContext ?? throw new ServiceAccessException(PluginFailureCode.Incompatible)).Resources));
        publisher.Publish<IPeerTargetCommands>(CapabilityId.Parse("peer.targets"), context => directory.CreateCommandsView(context.InstanceId,
            (context as IServiceBindingContext ?? throw new ServiceAccessException(PluginFailureCode.Incompatible)).Resources));
    }
    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        if (_expiry != null)
        {
            _expiry.RequestCancel();
            try { await _expiry.Completion.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_expiry.Completion.IsCompleted && _expiry.Completion.IsCanceled) { }
        }
        directory.Close();
    }
}
