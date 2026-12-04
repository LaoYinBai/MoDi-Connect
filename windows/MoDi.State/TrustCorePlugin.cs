using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Trust;

namespace MoDi.State;

/// <summary>Protected builtin CoreService (core.trust). Protection comes from host composition, never a manifest role claim.
/// Publishes read-only trust.directory and generation-scoped trust.updates without exposing mutable state or IHostControl commands.</summary>
public sealed class TrustCorePlugin(TrustDomainService service) : IPlugin, IServicePlugin
{
    public static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("core.trust"),
        Publisher = "modi.core",
        Version = "0.1.0",
        ApiRange = "^0.1.28",
        Roles = [PluginRole.CoreService],
        ProvidedServices =
        [
            new(CapabilityId.Parse("trust.directory"), "0.1.0"),
            new(CapabilityId.Parse("trust.updates"), "0.1.0"),
        ],
    };

    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.Resources.Defer(() =>
        {
            service.Dispose();
            return ValueTask.CompletedTask;
        });
        return Task.CompletedTask;
    }

    public void RegisterServices(IServicePublisher publisher)
    {
        publisher.Publish<ITrustDomainDirectory>(
            CapabilityId.Parse("trust.directory"),
            _ => service.CreateDirectoryView());
        publisher.Publish<ITrustUpdates>(
            CapabilityId.Parse("trust.updates"),
            context => service.CreateUpdatesView(
                (context as IServiceBindingContext ?? throw new ServiceAccessException(PluginFailureCode.Incompatible)).Resources));
    }

    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        service.Dispose();
        return Task.CompletedTask;
    }
}
