using MoDi.App.Contracts.Plugins;

namespace MoDi.Runtime;

public enum PluginGraphIssue { InvalidManifest, DuplicateIdentity, MissingDependency, AmbiguousCapability, Cycle }
public sealed class PluginGraphException(PluginGraphIssue issue, PluginId? affectedPlugin = null)
    : Exception("Plugin dependency graph rejected: " + issue)
{
    public PluginGraphIssue Issue { get; } = issue;
    public PluginId? AffectedPlugin { get; } = affectedPlugin;
}

/// <summary>
/// Pure selected-topology ordering, never code execution, version-range resolution or admission.
/// Version/provenance/permission compatibility must be validated separately before activation.
/// Missing optional dependencies remain absent; ambiguous services are never guessed.
/// </summary>
public static class PluginDependencyGraph
{
    public static IReadOnlyList<PluginId> Order(IEnumerable<PluginManifest> selected)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var manifests = selected.Take(129).ToArray();
        if (manifests.Length > 128) throw new PluginGraphException(PluginGraphIssue.InvalidManifest);
        var byId = new Dictionary<PluginId, PluginManifest>();
        foreach (var manifest in manifests)
        {
            if (manifest == null || PluginManifestValidator.CheckShape(manifest).Count > 0)
                throw new PluginGraphException(PluginGraphIssue.InvalidManifest, manifest?.Id);
            if (!byId.TryAdd(manifest.Id, manifest))
                throw new PluginGraphException(PluginGraphIssue.DuplicateIdentity, manifest.Id);
        }
        var edges = new Dictionary<PluginId, HashSet<PluginId>>();
        foreach (var manifest in manifests)
        {
            var dependencies = new HashSet<PluginId>();
            foreach (var package in manifest.PackageDependencies)
            {
                if (byId.ContainsKey(package.PluginId)) dependencies.Add(package.PluginId);
                else if (!package.Optional) throw new PluginGraphException(PluginGraphIssue.MissingDependency, manifest.Id);
            }
            foreach (var service in manifest.ServiceDependencies)
            {
                var providers = manifests.Where(provider => provider.ProvidedServices.Any(provided => provided.CapabilityId == service.CapabilityId)).ToArray();
                if (providers.Length > 1) throw new PluginGraphException(PluginGraphIssue.AmbiguousCapability, manifest.Id);
                if (providers.Length == 1) dependencies.Add(providers[0].Id);
                else if (!service.Optional) throw new PluginGraphException(PluginGraphIssue.MissingDependency, manifest.Id);
            }
            edges.Add(manifest.Id, dependencies);
        }
        var visiting = new HashSet<PluginId>();
        var visited = new HashSet<PluginId>();
        var order = new List<PluginId>();
        foreach (var id in byId.Keys.OrderBy(id => id.Value, StringComparer.Ordinal)) Visit(id);
        return Array.AsReadOnly(order.ToArray());

        void Visit(PluginId id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new PluginGraphException(PluginGraphIssue.Cycle, id);
            foreach (var dependency in edges[id].OrderBy(dependency => dependency.Value, StringComparer.Ordinal)) Visit(dependency);
            visiting.Remove(id);
            visited.Add(id);
            order.Add(id);
        }
    }
}
