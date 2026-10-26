namespace MoDi.App.Contracts.Plugins;

/// <summary>Optional service-provider role. The host binds publication to declared capabilities and this owner.</summary>
public interface IServicePlugin
{
    void RegisterServices(IServicePublisher publisher);
}

public interface IServicePublisher
{
    IServiceRegistration Publish<T>(CapabilityId capability, string contractVersion,
        Func<IServiceConsumerContext, T> factory) where T : class;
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

public sealed class ServiceAccessException(PluginFailureCode code) : Exception("Service access rejected: " + code)
{
    public PluginFailureCode Code { get; } = code;
}
