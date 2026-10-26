namespace MoDi.App.Contracts.Plugins;

public enum ManifestIssue
{
    UnsupportedSchema, InvalidIdentity, InvalidPublisher, MissingRole, UnknownRole,
    MissingVersionRequirement, InvalidCapability, InvalidPermission, SelfDependency,
    DuplicateDeclaration, MissingRemoteRequirement, UnexpectedRemoteInstall, InvalidDeployment, InvalidDeclaration,
}

/// <summary>Pure structural validation; success is never an execution or compatibility decision.</summary>
public static class PluginManifestValidator
{
    public static IReadOnlyList<ManifestIssue> CheckShape(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var issues = new HashSet<ManifestIssue>();
        if (manifest.SchemaVersion != 1) issues.Add(ManifestIssue.UnsupportedSchema);
        if (!PluginId.TryParse(manifest.Id.Value, out _)) issues.Add(ManifestIssue.InvalidIdentity);
        if (!CanonicalPluginIdentifier.IsValid(manifest.Publisher)) issues.Add(ManifestIssue.InvalidPublisher);
        if (!Declared(manifest.Version, 128) || !Declared(manifest.ApiRange))
            issues.Add(ManifestIssue.MissingVersionRequirement);
        if (manifest.Roles.Count == 0) issues.Add(ManifestIssue.MissingRole);
        if (manifest.Roles.Any(role => !Enum.IsDefined(role))) issues.Add(ManifestIssue.UnknownRole);
        if (!Enum.IsDefined(manifest.Deployment)) issues.Add(ManifestIssue.InvalidDeployment);
        if (manifest.ProvidedServices.Any(d => d is null) || manifest.PackageDependencies.Any(d => d is null) || manifest.ServiceDependencies.Any(d => d is null) ||
            manifest.RemoteRequirements.Any(r => r is null))
        {
            issues.Add(ManifestIssue.InvalidDeclaration);
            return Array.AsReadOnly(issues.Order().ToArray());
        }
        if (manifest.Roles.Distinct().Count() != manifest.Roles.Count ||
            manifest.ProvidedCapabilities.Distinct().Count() != manifest.ProvidedCapabilities.Count ||
            manifest.ProvidedServices.Select(d => d.CapabilityId).Distinct().Count() != manifest.ProvidedServices.Count ||
            manifest.PackageDependencies.Select(d => d.PluginId).Distinct().Count() != manifest.PackageDependencies.Count ||
            manifest.ServiceDependencies.Select(d => d.CapabilityId).Distinct().Count() != manifest.ServiceDependencies.Count ||
            manifest.RemoteRequirements.Select(d => d.CapabilityId).Distinct().Count() != manifest.RemoteRequirements.Count ||
            manifest.RequestedPermissions.Distinct(StringComparer.Ordinal).Count() != manifest.RequestedPermissions.Count)
            issues.Add(ManifestIssue.DuplicateDeclaration);

        foreach (var id in manifest.ProvidedCapabilities)
            if (!CapabilityId.TryParse(id.Value, out _)) issues.Add(ManifestIssue.InvalidCapability);
        foreach (var service in manifest.ProvidedServices)
        {
            if (!CapabilityId.TryParse(service.CapabilityId.Value, out _)) issues.Add(ManifestIssue.InvalidCapability);
            if (!Declared(service.ContractVersion, 128)) issues.Add(ManifestIssue.MissingVersionRequirement);
        }
        foreach (var permission in manifest.RequestedPermissions)
            if (!CanonicalPluginIdentifier.IsValid(permission)) issues.Add(ManifestIssue.InvalidPermission);
        foreach (var dependency in manifest.PackageDependencies)
        {
            if (!PluginId.TryParse(dependency.PluginId.Value, out _)) issues.Add(ManifestIssue.InvalidIdentity);
            if (dependency.PluginId == manifest.Id) issues.Add(ManifestIssue.SelfDependency);
            if (!Declared(dependency.VersionRange)) issues.Add(ManifestIssue.MissingVersionRequirement);
        }
        foreach (var dependency in manifest.ServiceDependencies)
        {
            if (!CapabilityId.TryParse(dependency.CapabilityId.Value, out _)) issues.Add(ManifestIssue.InvalidCapability);
            if (!Declared(dependency.ContractRange)) issues.Add(ManifestIssue.MissingVersionRequirement);
        }
        foreach (var requirement in manifest.RemoteRequirements)
        {
            if (!CapabilityId.TryParse(requirement.CapabilityId.Value, out _)) issues.Add(ManifestIssue.InvalidCapability);
            if (!Declared(requirement.ContractRange)) issues.Add(ManifestIssue.MissingVersionRequirement);
            if (requirement.CompanionPlugin is { } companion && !PluginId.TryParse(companion.Value, out _))
                issues.Add(ManifestIssue.InvalidIdentity);
        }
        if (manifest.Deployment == PluginDeployment.Coordinated && manifest.RemoteRequirements.Count == 0)
            issues.Add(ManifestIssue.MissingRemoteRequirement);
        if (manifest.Deployment == PluginDeployment.SingleEnd && manifest.RemoteRequirements.Any(r => r.CompanionPlugin != null))
            issues.Add(ManifestIssue.UnexpectedRemoteInstall);
        return Array.AsReadOnly(issues.Order().ToArray());
    }

    private static bool Declared(string? value, int maximum = 256) =>
        value is { Length: > 0 } && value.Length <= maximum && value == value.Trim() && !value.Any(char.IsControl);
}
