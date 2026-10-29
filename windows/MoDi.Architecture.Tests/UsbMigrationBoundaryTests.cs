namespace MoDi.Architecture.Tests;

public sealed class UsbMigrationBoundaryTests
{
    [Theory]
    [InlineData("using MoDi.Transports.Lan;")]
    [InlineData("using MoDi.Desktop.Links.Usb;")]
    [InlineData("using MoDi.Protocol;")]
    [InlineData("var info = new System.Diagnostics.ProcessStartInfo();")]
    [InlineData("import com.modi.connect.transports.p2p.P2pTransportPlugin")]
    public void Independent_usb_cannot_reuse_other_transports_legacy_wire_or_launch_processes(string source) =>
        Assert.NotEmpty(NextCoreDependencyPolicy.Violations("Usb", source));

    [Fact]
    public void Independent_windows_usb_has_only_the_sdk_dependency()
    {
        var project = ProjectFile.Load("windows/MoDi.Transports.Usb/MoDi.Transports.Usb.csproj");
        Assert.Empty(project.PackageReferences);
        Assert.Equal(["../MoDi.App.Contracts/MoDi.App.Contracts.csproj"], project.ProjectReferences.Select(reference => reference.Include));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Transports.Usb"), "*.cs"))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Usb", File.ReadAllText(path)));
    }

    [Fact]
    public void Independent_android_usb_is_a_portable_sdk_consumer_without_an_app_reference()
    {
        var build = File.ReadAllText(RepositoryLayout.Resolve("android/transport-usb/build.gradle.kts"));
        Assert.Contains("api(project(\":core-contracts\"))", build);
        Assert.DoesNotContain("com.android", build);
        Assert.DoesNotContain("project(\":app\")", build);
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/transport-usb/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Usb", File.ReadAllText(path)));
    }
}
