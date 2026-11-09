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
    public void Android_production_entry_no_longer_constructs_legacy_orchestrators(string path) =>
        Assert.Empty(NextCoreDependencyPolicy.Violations("ProductionRoot", File.ReadAllText(RepositoryLayout.Resolve(path))));

    [Fact]
    public void Android_shipped_source_and_manifest_do_not_retain_Core1_runtime_or_services()
    {
        Assert.False(File.Exists(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/ui/runtime/MoDiRuntime.kt")));
        Assert.False(File.Exists(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/platform/ui/UiHostComposition.kt")));
        var manifest = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/AndroidManifest.xml"));
        Assert.DoesNotContain(".StreamingService", manifest); Assert.DoesNotContain(".MediaProjectionService", manifest);
        Assert.Contains(".platform.runtime.NextCoreCaptureService", manifest);
    }
    [Fact]
    public void Onboarding_is_a_passive_diagnostic_not_a_second_ADB_or_legacy_listener_owner()
    {
        var source = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop/Platform/Onboarding/WindowsOnboardingService.cs"));
        Assert.DoesNotContain("ProcessStartInfo", source); Assert.DoesNotContain("Process.Start", source);
        Assert.DoesNotContain("TransportIdentity.AudioPort", source); Assert.DoesNotContain("TransportIdentity.HandshakePort", source);
    }
    [Fact]
    public void Android_audio_stop_does_not_close_the_core_session_shared_by_other_businesses()
    {
        var source = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/platform/runtime/NextCoreAndroidClient.kt"));
        var stop = source.Split("private suspend fun stopOwned()", StringSplitOptions.None)[1].Split("override fun setStreamVolume", StringSplitOptions.None)[0];
        Assert.DoesNotContain("session?.close()", stop);
    }
}
