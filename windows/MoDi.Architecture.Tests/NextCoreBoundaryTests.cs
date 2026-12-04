namespace MoDi.Architecture.Tests;

public sealed class NextCoreBoundaryTests
{
    [Theory]
    [InlineData("Contract", "using Avalonia.Controls; public interface ILeak { Control View { get; } }")]
    [InlineData("Contract", "import android.content.Context\ninterface ILeak { val context: Context }")]
    [InlineData("Business", "using MoDi.Transports.Lan; class AudioPlugin { }")]
    [InlineData("ProtocolConsumer", "using MoDi.Runtime; class CodecPlugin { }")]
    [InlineData("ProtocolConsumer", "using MoDi.Transports.Lan; class CodecPlugin { }")]
    [InlineData("ProtocolConsumer", "using System.Net.Sockets; class CodecPlugin { }")]
    [InlineData("ProtocolConsumer", "import com.modi.connect.transports.p2p.P2pUdpConnector")]
    [InlineData("Runtime", "using MoDi.Presentation; class Kernel { }")]
    [InlineData("Runtime", "using MoDi.Peers; class Kernel { }")]
    [InlineData("Runtime", "import com.modi.connect.peers.PeerDirectory")]
    [InlineData("Runtime", "using MoDi.Sessions; class Kernel { }")]
    [InlineData("Runtime", "import com.modi.connect.sessions.SessionRegistry")]
    [InlineData("Runtime", "using MoDi.State; class Kernel { }")]
    [InlineData("Runtime", "import com.modi.connect.state.NextCoreStateStore")]
    [InlineData("Runtime", "using MoDi.Transports.Lan; class Kernel { }")]
    [InlineData("Runtime", "import com.modi.connect.transports.lan.LanUdpConnector")]
    [InlineData("Lan", "using MoDi.Transports.P2p; class LanConnection { }")]
    [InlineData("P2p", "import com.modi.connect.transports.lan.LanUdp")]
    [InlineData("Lan", "using MoDi.Transports.Shared.Udp; class LanConnection { }")]
    [InlineData("P2p", "using MoDi.Transports.Shared.Udp; class P2pConnection { }")]
    [InlineData("Lan", "using MoDi.Protocol; class LanConnection { }")]
    [InlineData("Lan", "import com.modi.connect.core.factory.PlatformFactory")]
    [InlineData("P2p", "import com.modi.protocol.ITransport")]
    [InlineData("Lan", "namespace MoDi.Core { class WrongLayer {} }")]
    [InlineData("Lan", "class WrongLayer { MoDi.Core.LegacyFactory value; }")]
    public void Illegal_dependency_fixture_is_rejected(string role, string source)
    {
        Assert.NotEmpty(NextCoreDependencyPolicy.Violations(role, source));
    }

    [Theory]
    [InlineData("Business", "using MoDi.App.Contracts.Channels; class AudioPlugin { }")]
    [InlineData("Lan", "using System.Net.Sockets; class LanConnection { }")]
    [InlineData("P2p", "using System.Net.Sockets; class P2pConnection { }")]
    [InlineData("Lan", "var publisher = \"modi.core\";")]
    [InlineData("Contract", "// No Avalonia.Controls or android.content.Context may escape.\ninterface IPlugin {}")]
    public void Allowed_dependency_fixture_passes(string role, string source) =>
        Assert.Empty(NextCoreDependencyPolicy.Violations(role, source));

    [Fact]
    public void Current_candidate_contract_trees_have_no_illegal_dependencies()
    {
        string[] roots = ["windows/MoDi.App.Contracts/Plugins", "windows/MoDi.App.Contracts/Transports",
            "windows/MoDi.App.Contracts/Channels", "windows/MoDi.App.Contracts/Peers", "windows/MoDi.App.Contracts/Sessions",
            "windows/MoDi.App.Contracts/Protocols", "windows/MoDi.App.Contracts/Trust",
            "android/core-contracts/src/main/kotlin/com/modi/connect/core/plugins",
            "android/core-contracts/src/main/kotlin/com/modi/connect/core/transports", "android/core-contracts/src/main/kotlin/com/modi/connect/core/channels",
            "android/core-contracts/src/main/kotlin/com/modi/connect/core/peers", "android/core-contracts/src/main/kotlin/com/modi/connect/core/sessions",
            "android/core-contracts/src/main/kotlin/com/modi/connect/core/protocols", "android/core-contracts/src/main/kotlin/com/modi/connect/core/trust"];
        foreach (var root in roots)
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve(root), "*", SearchOption.AllDirectories)
                     .Where(path => path.EndsWith(".cs") || path.EndsWith(".kt")))
            Assert.True(NextCoreDependencyPolicy.Violations("Contract", File.ReadAllText(file)).Count == 0,
                Path.GetRelativePath(RepositoryLayout.Root, file));
    }

    [Fact]
    public void Runtime_cannot_depend_on_official_ui_or_business_implementations()
    {
        var project = ProjectFile.Load("windows/MoDi.Runtime/MoDi.Runtime.csproj");
        Assert.Empty(project.PackageReferences);
        Assert.Equal(new[] { "../MoDi.App.Contracts/MoDi.App.Contracts.csproj", "../MoDi.Plugin.Hosting/MoDi.Plugin.Hosting.csproj" },
            project.ProjectReferences.Select(reference => reference.Include));
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Runtime"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains("/obj/") && !file.Contains("\\obj\\") && !file.Contains("/bin/") && !file.Contains("\\bin\\")))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Runtime", File.ReadAllText(file)));
    }
    [Fact]
    public void Independent_lan_adapter_has_only_the_sdk_dependency_and_no_legacy_or_P2P_imports()
    {
        var project = ProjectFile.Load("windows/MoDi.Transports.Lan/MoDi.Transports.Lan.csproj");
        Assert.Empty(project.PackageReferences);
        Assert.Equal(["../MoDi.App.Contracts/MoDi.App.Contracts.csproj"], project.ProjectReferences.Select(reference => reference.Include));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Transports.Lan"), "*.cs", SearchOption.TopDirectoryOnly))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Lan", File.ReadAllText(path)));
        var platform = ProjectFile.Load("windows/MoDi.Transports.Lan.Windows/MoDi.Transports.Lan.Windows.csproj");
        Assert.Empty(platform.PackageReferences);
        Assert.Equal(["../MoDi.Transports.Lan/MoDi.Transports.Lan.csproj"], platform.ProjectReferences.Select(reference => reference.Include));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Transports.Lan.Windows"), "*.cs", SearchOption.TopDirectoryOnly))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Lan", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/transport-lan/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Lan", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/transport-lan-android/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Lan", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/core-runtime/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("Runtime", File.ReadAllText(path)));
    }
    [Fact]
    public void Independent_P2p_adapter_has_only_the_sdk_and_no_LAN_or_shared_UDP_implementation()
    {
        var project = ProjectFile.Load("windows/MoDi.Transports.P2p/MoDi.Transports.P2p.csproj");
        Assert.Empty(project.PackageReferences);
        Assert.Equal(["../MoDi.App.Contracts/MoDi.App.Contracts.csproj"], project.ProjectReferences.Select(reference => reference.Include));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Transports.P2p"), "*.cs", SearchOption.TopDirectoryOnly))
            Assert.Empty(NextCoreDependencyPolicy.Violations("P2p", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/transport-p2p/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("P2p", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/transport-p2p-android/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("P2p", File.ReadAllText(path)));
    }
    [Fact]
    public void Protocol_consumer_uses_only_public_sdk_and_approved_binary_not_concrete_platforms_or_kernel()
    {
        var project = ProjectFile.Load("windows/MoDi.Protocol.Adapter/MoDi.Protocol.Adapter.csproj");
        Assert.Equal(["../MoDi.App.Contracts/MoDi.App.Contracts.csproj"], project.ProjectReferences.Select(reference => reference.Include));
        Assert.Equal(["MoDi.Protocol"], project.PackageReferences.Select(reference => reference.Id));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Protocol.Adapter"), "*.cs", SearchOption.TopDirectoryOnly))
            Assert.Empty(NextCoreDependencyPolicy.Violations("ProtocolConsumer", File.ReadAllText(path)));
        foreach (var path in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/protocol-adapter/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
            Assert.Empty(NextCoreDependencyPolicy.Violations("ProtocolConsumer", File.ReadAllText(path)));
    }
}
