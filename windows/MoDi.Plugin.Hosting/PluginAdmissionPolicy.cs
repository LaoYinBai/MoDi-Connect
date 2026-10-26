using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public enum PluginAdmissionIssue { InvalidManifest, ApiIncompatible, UnsupportedRange, ProtectedIdentity, ProtectedService,
    PermissionUnavailable, DependencyMissing, DependencyIncompatible, AmbiguousService }

/// <summary>Host-supplied environment, independent of App Version/Build. Candidate range subset is exact or '*';
/// unsupported expressions fail closed until P05 supplies the mature range resolver. No role/source whitelist.</summary>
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
        if (!Matches(manifest.ApiRange, _api, issues)) issues.Add(PluginAdmissionIssue.ApiIncompatible);
        if (manifest.RequestedPermissions.Any(permission => !_permissions.Contains(permission))) issues.Add(PluginAdmissionIssue.PermissionUnavailable);
        var reservedServices = _available.Where(item => _protected.Contains(item.Id)).SelectMany(item => item.ProvidedServices).Select(item => item.CapabilityId).ToHashSet();
        if (manifest.ProvidedServices.Any(service => reservedServices.Contains(service.CapabilityId))) issues.Add(PluginAdmissionIssue.ProtectedService);
        foreach (var dependency in manifest.PackageDependencies)
        {
            var provider = _available.SingleOrDefault(item => item.Id == dependency.PluginId);
            if (provider == null) { if (!dependency.Optional) issues.Add(PluginAdmissionIssue.DependencyMissing); }
            else if (!Matches(dependency.VersionRange, provider.Version, issues)) issues.Add(PluginAdmissionIssue.DependencyIncompatible);
        }
        foreach (var dependency in manifest.ServiceDependencies)
        {
            var providers = _available.SelectMany(item => item.ProvidedServices).Where(item => item.CapabilityId == dependency.CapabilityId).ToArray();
            if (providers.Length == 0) { if (!dependency.Optional) issues.Add(PluginAdmissionIssue.DependencyMissing); }
            else if (providers.Length != 1) issues.Add(PluginAdmissionIssue.AmbiguousService);
            else if (!Matches(dependency.ContractRange, providers[0].ContractVersion, issues)) issues.Add(PluginAdmissionIssue.DependencyIncompatible);
        }
        // Remote requirements are validated structurally, never interpreted as consent or a ready peer here.
        return Array.AsReadOnly(issues.Order().ToArray());
    }
    private bool Matches(string range, string provided, HashSet<PluginAdmissionIssue> issues)
    {
        if (_rangeMatches != null) return _rangeMatches(range, provided);
        if (range == "*") return true;
        if (!PluginPackageDeclaration.CanonicalVersion(range)) { issues.Add(PluginAdmissionIssue.UnsupportedRange); return false; }
        return string.Equals(range, provided, StringComparison.Ordinal); // Exact identity only, never lexical version ordering.
    }
}
