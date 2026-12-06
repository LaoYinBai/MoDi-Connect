using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public enum PluginAdmissionIssue { InvalidManifest, ApiIncompatible, UnsupportedRange, ProtectedIdentity, ProtectedService,
    PermissionUnavailable, DependencyMissing, DependencyIncompatible, AmbiguousService, UnsupportedRole }

/// <summary>Host-supplied environment, independent of App Version/Build. Shared NPM range contract via a mature solver.
/// Invalid expressions fail closed. No role/source whitelist.</summary>
public sealed class PluginAdmissionPolicy
{
    private readonly string _api;
    private readonly PluginManifest[] _available;
    private readonly HashSet<PluginId> _protected;
    private readonly HashSet<string> _permissions;
    private readonly Func<string, string, bool>? _rangeMatches;
    public PluginAdmissionPolicy(string apiVersion, IEnumerable<PluginManifest> available, IEnumerable<PluginId> protectedIds,
        IEnumerable<string> declarationOnlyPermissions, IEnumerable<string> grantedPermissions,
        Func<string, string, bool>? rangeMatches = null)
    {
        if (!PluginPackageDeclaration.CanonicalVersion(apiVersion)) throw new ArgumentException("Invalid candidate API identity");
        _api = apiVersion; _available = available.Take(129).ToArray();
        if (_available.Length > 128 || _available.Any(item => PluginManifestValidator.CheckShape(item).Count != 0) ||
            _available.Select(item => item.Id).Distinct().Count() != _available.Length) throw new ArgumentException("Invalid admission environment");
        _protected = protectedIds.ToHashSet();
        _permissions = declarationOnlyPermissions.Concat(grantedPermissions).ToHashSet(StringComparer.Ordinal);
        _rangeMatches = rangeMatches;
    }
    public IReadOnlyList<PluginAdmissionIssue> Check(PluginManifest manifest)
    {
        var issues = new HashSet<PluginAdmissionIssue>();
        if (PluginManifestValidator.CheckShape(manifest).Count != 0) return [PluginAdmissionIssue.InvalidManifest];
        if (_protected.Contains(manifest.Id)) issues.Add(PluginAdmissionIssue.ProtectedIdentity);
        foreach (var issue in PluginVersionCompatibility.Check(manifest, _available, _api, _rangeMatches))
            issues.Add(Enum.Parse<PluginAdmissionIssue>(issue.ToString()));
        if (manifest.RequestedPermissions.Any(permission => !_permissions.Contains(permission))) issues.Add(PluginAdmissionIssue.PermissionUnavailable);
        if (manifest.Roles.Any(role => role is PluginRole.DataPipeline or PluginRole.Policy or PluginRole.ExternalBridge))
            issues.Add(PluginAdmissionIssue.UnsupportedRole);
        var reservedServices = _available.Where(item => _protected.Contains(item.Id)).SelectMany(item => item.ProvidedServices).Select(item => item.CapabilityId).ToHashSet();
        if (manifest.ProvidedServices.Any(service => reservedServices.Contains(service.CapabilityId))) issues.Add(PluginAdmissionIssue.ProtectedService);
        // Remote requirements are validated structurally, never interpreted as consent or a ready peer here.
        return Array.AsReadOnly(issues.Order().ToArray());
    }
}
