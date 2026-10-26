using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Runtime.Tests;

public sealed class PluginDependencyGraphTests
{
    [Fact]
    public void Package_and_service_edges_initialize_providers_before_consumers()
    {
        var provider = Manifest("core.identity") with { ProvidedServices = [new(CapabilityId.Parse("peer.identity"), "0.1.0")] };
        var consumer = Manifest("community.audio") with
        {
            PackageDependencies = [new(provider.Id, "*")],
            ServiceDependencies = [new(CapabilityId.Parse("peer.identity"), "*")],
        };
        Assert.Equal(new[] { provider.Id, consumer.Id }, PluginDependencyGraph.Order([consumer, provider]));
    }

    [Fact]
    public void Missing_required_dependency_is_diagnostic_before_plugin_code_runs()
    {
        var consumer = Manifest("community.audio") with { PackageDependencies = [new(PluginId.Parse("missing.provider"), "*")] };
        var error = Assert.Throws<PluginGraphException>(() => PluginDependencyGraph.Order([consumer]));
        Assert.Equal(PluginGraphIssue.MissingDependency, error.Issue);
    }

    [Fact]
    public void Missing_optional_dependency_is_not_synthesized()
    {
        var consumer = Manifest("community.audio") with { PackageDependencies = [new(PluginId.Parse("missing.optional"), "*", true)] };
        Assert.Equal(new[] { consumer.Id }, PluginDependencyGraph.Order([consumer]));
    }

    [Fact]
    public void Selected_dependency_cycle_is_rejected()
    {
        var first = Manifest("community.first") with { PackageDependencies = [new(PluginId.Parse("community.second"), "*")] };
        var second = Manifest("community.second") with { PackageDependencies = [new(first.Id, "*")] };
        Assert.Equal(PluginGraphIssue.Cycle, Assert.Throws<PluginGraphException>(() =>
            PluginDependencyGraph.Order([first, second])).Issue);
    }

    [Fact]
    public void Ambiguous_service_provider_is_not_picked_from_file_or_registration_order()
    {
        var capability = CapabilityId.Parse("peer.identity");
        var first = Manifest("community.first") with { ProvidedServices = [new(capability, "0.1.0")] };
        var second = Manifest("community.second") with { ProvidedServices = [new(capability, "0.1.0")] };
        var consumer = Manifest("community.consumer") with { ServiceDependencies = [new(capability, "*")] };
        Assert.Equal(PluginGraphIssue.AmbiguousCapability, Assert.Throws<PluginGraphException>(() =>
            PluginDependencyGraph.Order([consumer, first, second])).Issue);
    }

    [Fact]
    public void Duplicate_identity_and_invalid_shape_cannot_enter_graph()
    {
        var plugin = Manifest("community.local");
        Assert.Equal(PluginGraphIssue.DuplicateIdentity, Assert.Throws<PluginGraphException>(() =>
            PluginDependencyGraph.Order([plugin, plugin])).Issue);
        Assert.Equal(PluginGraphIssue.InvalidManifest, Assert.Throws<PluginGraphException>(() =>
            PluginDependencyGraph.Order([plugin with { SchemaVersion = 99 }])).Issue);
    }

    [Fact]
    public void Business_capability_claim_cannot_satisfy_service_dependency()
    {
        var capability = CapabilityId.Parse("peer.identity");
        var feature = Manifest("community.feature") with { ProvidedCapabilities = [capability] };
        var consumer = Manifest("community.consumer") with { ServiceDependencies = [new(capability, "*")] };
        Assert.Equal(PluginGraphIssue.MissingDependency, Assert.Throws<PluginGraphException>(() =>
            PluginDependencyGraph.Order([feature, consumer])).Issue);
    }

    [Fact]
    public void Topological_order_is_deterministic_for_independent_roots()
    {
        var first = Manifest("community.a");
        var second = Manifest("community.z");
        Assert.Equal(PluginDependencyGraph.Order([first, second]), PluginDependencyGraph.Order([second, first]));
    }

    internal static PluginManifest Manifest(string id) => new()
    {
        Id = PluginId.Parse(id), Publisher = "test.publisher", Version = "0.1.0", ApiRange = "*",
        Roles = [PluginRole.Business],
    };
}
