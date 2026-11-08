namespace MoDi.Architecture.Tests;

/// <summary>C00 diagnostic gate. C08 changes the live-entry assertion to Empty after consumer migration.
/// This narrow source tripwire is not compilation/ownership/runtime evidence.</summary>
public sealed class ProductionTakeoverBoundaryTests
{
    [Theory]
    [InlineData("var runtime = new ReceiverLinkRuntime(new LinkManager());")]
    [InlineData("val owner = ApplicationBackendOwner({ MoDiRuntime(this) }, { it.start() })")]
    [InlineData("var adapter = new LegacyTransportSessionAdapter(link);")]
    public void Legacy_orchestrator_construction_is_rejected(string source) =>
        Assert.NotEmpty(NextCoreDependencyPolicy.Violations("ProductionRoot", source));

    [Theory]
    [InlineData("var product = new NextCoreProductComposition(services);")]
    [InlineData("val product = NextCoreProductComposition(platform)")]
    public void New_product_composition_is_allowed(string source) =>
        Assert.Empty(NextCoreDependencyPolicy.Violations("ProductionRoot", source));

    [Fact]
    public void Windows_production_entry_no_longer_constructs_legacy_orchestrators() =>
        Assert.Empty(NextCoreDependencyPolicy.Violations("ProductionRoot", File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop/Composition/ProductionComposition.cs"))));

    [Theory]
    [InlineData("android/app/src/main/java/com/modi/connect/MoDiApplication.kt")]
    public void Live_legacy_entry_is_diagnosed_until_the_C08_takeover(string path) =>
        Assert.NotEmpty(NextCoreDependencyPolicy.Violations("ProductionRoot", File.ReadAllText(RepositoryLayout.Resolve(path))));
}
