using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

/// <summary>Pure capability planning. Suggestions grant neither consent nor installation authority.
/// Caller supplies capabilities negotiated on a current authenticated session, not manifest claims.</summary>
public static class PluginCompanionPlanner
{
    public sealed record PlanResult(IReadOnlyList<RemoteCapabilityRequirement> MissingCapabilities,
        IReadOnlyList<PluginId> InstallCandidates) { public bool IsReady => MissingCapabilities.Count == 0; }
    public static PlanResult Plan(PluginManifest manifest, IReadOnlyList<ProvidedService> capabilities)
    {
        var missing = manifest.RemoteRequirements.Where(requirement => !capabilities.Any(service =>
            service.CapabilityId == requirement.CapabilityId && PluginVersionRange.Matches(requirement.ContractRange, service.ContractVersion))).ToArray();
        var candidates = manifest.Deployment == PluginDeployment.Coordinated
            ? missing.Where(item => item.CompanionPlugin.HasValue).Select(item => item.CompanionPlugin!.Value).Distinct().ToArray() : [];
        return new(Array.AsReadOnly(missing), Array.AsReadOnly(candidates));
    }
}
