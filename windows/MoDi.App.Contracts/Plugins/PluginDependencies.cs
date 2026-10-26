namespace MoDi.App.Contracts.Plugins;

public sealed record PackageDependency(PluginId PluginId, string VersionRange, bool Optional = false);
public sealed record ServiceDependency(CapabilityId CapabilityId, string ContractRange, bool Optional = false);
public sealed record ProvidedService(CapabilityId CapabilityId, string ContractVersion);
public sealed record RemoteCapabilityRequirement(
    CapabilityId CapabilityId, string ContractRange, PluginId? CompanionPlugin = null);
