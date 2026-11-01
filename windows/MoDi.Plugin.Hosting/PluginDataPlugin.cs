using System.Collections.Concurrent;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

/// <summary>Product-owned data service, not a kernel special case. Caller identity comes only from the scoped resolver.</summary>
public sealed class PluginDataPlugin(Func<PluginId, string> ownedDirectory) : IPlugin, IServicePlugin
{
    private readonly ConcurrentDictionary<PluginId, Lazy<IPluginDataStore>> _stores = new();
    public static CapabilityId Capability => CapabilityId.Parse("plugin.data");
    public static PluginManifest Declaration => new() {
        Id = PluginId.Parse("core.plugin-data"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.7",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(Capability, "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IPluginDataStore>(Capability,
        context => _stores.GetOrAdd(context.PluginId, id => new Lazy<IPluginDataStore>(() => new FilePluginDataStore(ownedDirectory(id)))).Value);
    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
