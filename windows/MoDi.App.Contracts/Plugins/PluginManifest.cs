namespace MoDi.App.Contracts.Plugins;

public enum PluginRole { Business, Transport, CoreService, Ui, DataPipeline, Policy, ExternalBridge }
public enum PluginDeployment { SingleEnd, Coordinated }

/// <summary>
/// Static declarations only. Neither a role, publisher claim nor a valid shape grants host authority.
/// Version/range compatibility, package provenance and execution admission are separate checks.
/// </summary>
public sealed record PluginManifest
{
    public int SchemaVersion { get; init; } = 1;
    public PluginId Id { get; init; }
    public string Publisher { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string ApiRange { get; init; } = string.Empty;
    public PluginDeployment Deployment { get; init; }

    private IReadOnlyList<PluginRole> _roles = [];
    public IReadOnlyList<PluginRole> Roles { get => _roles; init => _roles = Freeze(value); }
    private IReadOnlyList<CapabilityId> _providedCapabilities = [];
    public IReadOnlyList<CapabilityId> ProvidedCapabilities
    { get => _providedCapabilities; init => _providedCapabilities = Freeze(value); }
    private IReadOnlyList<ProvidedService> _providedServices = [];
    public IReadOnlyList<ProvidedService> ProvidedServices
    { get => _providedServices; init => _providedServices = Freeze(value); }
    private IReadOnlyList<PackageDependency> _packageDependencies = [];
    public IReadOnlyList<PackageDependency> PackageDependencies
    { get => _packageDependencies; init => _packageDependencies = Freeze(value); }
    private IReadOnlyList<ServiceDependency> _serviceDependencies = [];
    public IReadOnlyList<ServiceDependency> ServiceDependencies
    { get => _serviceDependencies; init => _serviceDependencies = Freeze(value); }
    private IReadOnlyList<RemoteCapabilityRequirement> _remoteRequirements = [];
    public IReadOnlyList<RemoteCapabilityRequirement> RemoteRequirements
    { get => _remoteRequirements; init => _remoteRequirements = Freeze(value); }
    private IReadOnlyList<string> _requestedPermissions = [];
    public IReadOnlyList<string> RequestedPermissions
    { get => _requestedPermissions; init => _requestedPermissions = Freeze(value); }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T>? source) =>
        Array.AsReadOnly(source?.ToArray() ?? []);
}
