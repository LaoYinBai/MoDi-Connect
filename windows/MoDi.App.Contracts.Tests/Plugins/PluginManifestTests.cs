using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class PluginManifestTests
{
    [Fact]
    public void Provided_service_contract_version_is_static_and_separate_from_business_capabilities()
    {
        var capability = CapabilityId.Parse("community.echo");
        var manifest = Valid() with
        {
            ProvidedCapabilities = [capability],
            ProvidedServices = [new(capability, "0.1.0")],
        };
        Assert.Empty(PluginManifestValidator.CheckShape(manifest));
        Assert.Contains(ManifestIssue.MissingVersionRequirement,
            PluginManifestValidator.CheckShape(manifest with { ProvidedServices = [new(capability, "")] }));
    }
    private static PluginManifest Valid() => new()
    {
        Id = PluginId.Parse("community.echo"), Publisher = "community.author",
        Version = "0.1.0", ApiRange = ">=0.1.0 <0.2.0",
        Roles = [PluginRole.Business],
    };

    [Fact]
    public void Local_declaration_is_valid_without_remote_install_requirements()
    {
        Assert.Empty(PluginManifestValidator.CheckShape(Valid()));
    }

    [Fact]
    public void Single_end_can_require_an_existing_remote_capability_but_not_force_companion_install()
    {
        var capability = CapabilityId.Parse("community.echo");
        var manifest = Valid() with { RemoteRequirements = [new(capability, "^1.0.0")] };
        Assert.Empty(PluginManifestValidator.CheckShape(manifest));
        var install = manifest with
        {
            RemoteRequirements = [new(capability, "^1.0.0", PluginId.Parse("community.companion"))],
        };
        Assert.Contains(ManifestIssue.UnexpectedRemoteInstall, PluginManifestValidator.CheckShape(install));
    }

    [Fact]
    public void Coordinated_deployment_must_describe_compatible_remote_capability()
    {
        var missing = Valid() with { Deployment = PluginDeployment.Coordinated };
        Assert.Contains(ManifestIssue.MissingRemoteRequirement, PluginManifestValidator.CheckShape(missing));
        var present = missing with
        {
            RemoteRequirements = [new(CapabilityId.Parse("community.echo"), ">=1.0.0 <2.0.0")],
        };
        Assert.Empty(PluginManifestValidator.CheckShape(present));
    }

    [Fact]
    public void Manifest_snapshots_caller_collections()
    {
        var roles = new List<PluginRole> { PluginRole.Business };
        var dependencies = new List<PackageDependency>();
        var manifest = Valid() with { Roles = roles, PackageDependencies = dependencies };
        roles.Clear();
        dependencies.Add(new(PluginId.Parse("unrelated.package"), "*"));
        Assert.Equal([PluginRole.Business], manifest.Roles);
        Assert.Empty(manifest.PackageDependencies);
    }

    [Fact]
    public void Invalid_shape_reports_errors_instead_of_granting_execution()
    {
        var invalid = Valid() with { SchemaVersion = 99, Id = default, Roles = [], ApiRange = "" };
        var issues = PluginManifestValidator.CheckShape(invalid);
        Assert.Contains(ManifestIssue.UnsupportedSchema, issues);
        Assert.Contains(ManifestIssue.InvalidIdentity, issues);
        Assert.Contains(ManifestIssue.MissingRole, issues);
        Assert.Contains(ManifestIssue.MissingVersionRequirement, issues);
    }

    [Fact]
    public void Dependencies_and_permissions_are_declared_without_mutating_host_state()
    {
        var invalid = Valid() with
        {
            PackageDependencies = [new(PluginId.Parse("community.echo"), "*" )],
            ServiceDependencies = [new(default, "")],
            RequestedPermissions = ["../host-secrets"],
        };
        var issues = PluginManifestValidator.CheckShape(invalid);
        Assert.Contains(ManifestIssue.SelfDependency, issues);
        Assert.Contains(ManifestIssue.InvalidCapability, issues);
        Assert.Contains(ManifestIssue.MissingVersionRequirement, issues);
        Assert.Contains(ManifestIssue.InvalidPermission, issues);
    }

    [Fact]
    public void Null_nested_declarations_are_reported_without_crashing_the_reader()
    {
        var manifest = Valid() with { PackageDependencies = [null!] };
        Assert.NotEmpty(PluginManifestValidator.CheckShape(manifest));
    }
}
