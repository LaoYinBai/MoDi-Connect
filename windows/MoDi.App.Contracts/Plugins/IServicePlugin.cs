namespace MoDi.App.Contracts.Plugins;

/// <summary>Optional service-provider role. The host binds publication to declared capabilities and this owner.</summary>
public interface IServicePlugin
{
    void RegisterServices(IServicePublisher publisher);
}

public interface IServicePublisher
{
    IServiceRegistration Publish<T>(CapabilityId capability,
        Func<IServiceConsumerContext, T> factory) where T : class;
    /// <summary>Registers a lazy async factory, not an already created service. Acquire awaits creation
    /// within one cancellable binding; register owned effects on context.Resources before awaiting I/O.</summary>
    IServiceRegistration PublishAsyncFactory<T>(CapabilityId capability,
        Func<IServiceBindingContext, CancellationToken, Task<T>> factory) where T : class;
}

public interface IServiceRegistration
{
    Task ReleaseAsync(CancellationToken cancellationToken);
}

public interface IServiceConsumerContext
{
    PluginId PluginId { get; }
    PluginInstanceId InstanceId { get; }
    BusinessInstanceRequest? Business { get; }
}

/// <summary>Optional factory context. Resources belong to this one service lease, not the provider or whole consumer.</summary>
public interface IServiceBindingContext : IServiceConsumerContext
{
    IResourceScope Resources { get; }
}

public sealed class ServiceAccessException(PluginFailureCode code) : Exception("Service access rejected: " + code)
{
    public PluginFailureCode Code { get; } = code;
}
