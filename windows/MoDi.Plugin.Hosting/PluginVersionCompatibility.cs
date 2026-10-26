using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public enum PluginVersionIssue { ApiIncompatible, UnsupportedRange, DependencyMissing, DependencyIncompatible, AmbiguousService }

/// <summary>Pure compatibility of an already selected set; not dependency selection, source trust or permissions.</summary>
public static class PluginVersionCompatibility
{
    public static IReadOnlyList<PluginVersionIssue> Check(PluginManifest manifest, IReadOnlyList<PluginManifest> available, string apiVersion,
        Func<string, string, bool>? matches = null)
    {
        var issues = new HashSet<PluginVersionIssue>();
        bool Match(string range, string provided)
        {
            if (matches != null) return matches(range, provided);
            if (!PluginVersionRange.IsValidRange(range)) { issues.Add(PluginVersionIssue.UnsupportedRange); return false; }
            return PluginVersionRange.Matches(range, provided);
        }
        if (!Match(manifest.ApiRange, apiVersion)) issues.Add(PluginVersionIssue.ApiIncompatible);
        foreach (var dependency in manifest.PackageDependencies)
        {
            var provider = available.SingleOrDefault(item => item.Id == dependency.PluginId);
            if (provider == null) { if (!dependency.Optional) issues.Add(PluginVersionIssue.DependencyMissing); }
            else if (!Match(dependency.VersionRange, provider.Version)) issues.Add(PluginVersionIssue.DependencyIncompatible);
        }
        foreach (var dependency in manifest.ServiceDependencies)
        {
            var providers = available.SelectMany(item => item.ProvidedServices).Where(item => item.CapabilityId == dependency.CapabilityId).ToArray();
            if (providers.Length == 0) { if (!dependency.Optional) issues.Add(PluginVersionIssue.DependencyMissing); }
            else if (providers.Length != 1) issues.Add(PluginVersionIssue.AmbiguousService);
            else if (!Match(dependency.ContractRange, providers[0].ContractVersion)) issues.Add(PluginVersionIssue.DependencyIncompatible);
        }
        return Array.AsReadOnly(issues.Order().ToArray());
    }
}
