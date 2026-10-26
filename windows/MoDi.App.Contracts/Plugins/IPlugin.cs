namespace MoDi.App.Contracts.Plugins;

/// <summary>
/// One loaded implementation, separate from its business instances.
/// Host serializes initialize/release; release success means owned work is actually cleaned up.
/// Cancellation requests do not prove completion. A failed release cannot authorize replacement.
/// </summary>
public interface IPlugin
{
    Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken);
    Task ReleaseAsync(CancellationToken cancellationToken);
}

public interface IPluginContext
{
    PluginId PluginId { get; }
    PluginInstanceId InstanceId { get; }
    IServiceResolver Services { get; }
    IResourceScope Resources { get; }
}

/// <summary>Host-bound resolver. No registry mutation or unscoped host service provider is exposed.</summary>
public interface IServiceResolver
{
    Task<IServiceLease<T>> AcquireAsync<T>(CapabilityId capability, CancellationToken cancellationToken) where T : class;
}

/// <summary>Dispose releases only this consumer's usage, never ownership of a shared provider.</summary>
public interface IServiceLease<out T> : IAsyncDisposable where T : class
{
    T Service { get; }
}
