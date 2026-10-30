namespace MoDi.Architecture.Tests;

public sealed class BluetoothMigrationBoundaryTests
{
    [Theory]
    [InlineData("using MoDi.Transports.Usb;")]
    [InlineData("using MoDi.Desktop;")]
    [InlineData("using MoDi.Protocol;")]
    [InlineData("import com.modi.connect.transports.p2p.P2pTransportPlugin")]
    [InlineData("new System.Diagnostics.ProcessStartInfo()")]
    public void Illegal_cross_transport_or_legacy_dependency_is_rejected(string source) => Assert.NotEmpty(NextCoreDependencyPolicy.Violations("Bluetooth", source));

    [Fact]
    public void Bluetooth_production_trees_are_independent()
    {
        var core = ProjectFile.Load("windows/MoDi.Transports.Bluetooth/MoDi.Transports.Bluetooth.csproj");
        Assert.Empty(core.PackageReferences);
        Assert.Equal(["../MoDi.App.Contracts/MoDi.App.Contracts.csproj"], core.ProjectReferences.Select(reference => reference.Include));
        var native = ProjectFile.Load("windows/MoDi.Transports.Bluetooth.Windows/MoDi.Transports.Bluetooth.Windows.csproj");
        Assert.Empty(native.PackageReferences);
        Assert.Equal(["../MoDi.Transports.Bluetooth/MoDi.Transports.Bluetooth.csproj"], native.ProjectReferences.Select(reference => reference.Include));
        foreach (var root in new[] { "windows/MoDi.Transports.Bluetooth", "windows/MoDi.Transports.Bluetooth.Windows" })
            foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve(root), "*.cs", SearchOption.TopDirectoryOnly))
                Assert.Empty(NextCoreDependencyPolicy.Violations("Bluetooth", File.ReadAllText(path)));
        foreach (var root in new[] { "android/transport-bluetooth/src/main/kotlin", "android/transport-bluetooth-android/src/main/kotlin" })
            foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve(root), "*.kt", SearchOption.AllDirectories))
                Assert.Empty(NextCoreDependencyPolicy.Violations("Bluetooth", File.ReadAllText(path)));
    }
}
