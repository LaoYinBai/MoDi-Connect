using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginAdmissionPolicyTests
{
    [Fact]
    public void Mature_ranges_apply_to_api_package_and_service_consumers()
    {
        var cap = CapabilityId.Parse("test.counter");
        var provider = Manifest("core.provider", exports: [new(cap, "0.1.0")]);
        var policy = new PluginAdmissionPolicy("0.1.0", [provider], [], [], []);
        Assert.Empty(policy.Check(Manifest("community.ranged", "^0.1.0",
            packages: [new(provider.Id, ">=0.1.0 <1.0.0")], services: [new(cap, "~0.1.0")])));
    }
    private static PluginManifest Manifest(string id, string api = "*", IReadOnlyList<string>? permissions = null,
        IReadOnlyList<PackageDependency>? packages = null, IReadOnlyList<ServiceDependency>? services = null,
        IReadOnlyList<ProvidedService>? exports = null) => new()
    {
        Id = PluginId.Parse(id), Publisher = "test.publisher", Version = "0.1.0", ApiRange = api, Roles = [PluginRole.Business],
        RequestedPermissions = permissions ?? [], PackageDependencies = packages ?? [], ServiceDependencies = services ?? [], ProvidedServices = exports ?? [],
    };
    [Fact]
    public void Exact_candidate_api_and_declaration_only_permission_are_allowed()
    {
        var policy = new PluginAdmissionPolicy("0.1.0", [], [], ["clipboard.history"], []);
        Assert.Empty(policy.Check(Manifest("community.test", "0.1.0", ["clipboard.history"])));
    }
    [Fact]
    public void Unknown_api_or_ungranted_permission_is_diagnostic_before_code_execution()
    {
        var policy = new PluginAdmissionPolicy("0.1.0", [], [], [], []);
        Assert.Contains(PluginAdmissionIssue.ApiIncompatible, policy.Check(Manifest("community.test", "9.0.0")));
        Assert.Contains(PluginAdmissionIssue.PermissionUnavailable, policy.Check(Manifest("community.test", permissions: ["filesystem.unrestricted"])));
        Assert.Contains(PluginAdmissionIssue.UnsupportedRange, policy.Check(Manifest("community.test", "not-a-range")));
    }
    [Fact]
    public void Protected_id_and_service_cannot_be_taken_over_by_role_claims()
    {
        var cap = CapabilityId.Parse("peer.identity");
        var core = Manifest("core.identity", exports: [new(cap, "0.1.0")]);
        var policy = new PluginAdmissionPolicy("0.1.0", [core], [core.Id], [], []);
        Assert.Contains(PluginAdmissionIssue.ProtectedIdentity, policy.Check(core));
        Assert.Contains(PluginAdmissionIssue.ProtectedService, policy.Check(Manifest("community.claim", exports: [new(cap, "0.1.0")])));
    }
    [Fact]
    public void Dependencies_must_match_real_provider_and_optional_absence_is_not_faked()
    {
        var cap = CapabilityId.Parse("test.counter");
        var provider = Manifest("core.provider", exports: [new(cap, "0.1.0")]);
        var policy = new PluginAdmissionPolicy("0.1.0", [provider], [], [], []);
        Assert.Empty(policy.Check(Manifest("community.local", packages: [new(PluginId.Parse("missing.optional"), "*", true)], services: [new(cap, "*")])));
        Assert.Contains(PluginAdmissionIssue.DependencyMissing, policy.Check(Manifest("community.local", packages: [new(PluginId.Parse("missing.required"), "*")])));
        Assert.Contains(PluginAdmissionIssue.DependencyIncompatible, policy.Check(Manifest("community.local", services: [new(cap, "9.0.0")])));
    }
    [Fact]
    public void Missing_remote_peer_does_not_trigger_install_or_block_local_package_validation()
    {
        var manifest = Manifest("community.coordinated") with { Deployment = PluginDeployment.Coordinated,
            RemoteRequirements = [new(CapabilityId.Parse("test.remote"), "*", PluginId.Parse("community.companion"))] };
        Assert.Empty(new PluginAdmissionPolicy("0.1.0", [], [], [], []).Check(manifest));
    }
}
