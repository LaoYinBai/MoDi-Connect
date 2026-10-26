namespace MoDi.Architecture.Tests;

public sealed class NextCoreBoundaryTests
{
    [Theory]
    [InlineData("Contract", "using Avalonia.Controls; public interface ILeak { Control View { get; } }")]
    [InlineData("Contract", "import android.content.Context\ninterface ILeak { val context: Context }")]
    [InlineData("Business", "using MoDi.Transports.Lan; class AudioPlugin { }")]
    [InlineData("Runtime", "using MoDi.Presentation; class Kernel { }")]
    [InlineData("Lan", "using MoDi.Transports.P2p; class LanConnection { }")]
    [InlineData("P2p", "import com.modi.connect.transports.lan.LanUdp")]
    [InlineData("Lan", "using MoDi.Transports.Shared.Udp; class LanConnection { }")]
    [InlineData("P2p", "using MoDi.Transports.Shared.Udp; class P2pConnection { }")]
    public void Illegal_dependency_fixture_is_rejected(string role, string source)
    {
        Assert.NotEmpty(NextCoreDependencyPolicy.Violations(role, source));
    }

    [Theory]
    [InlineData("Business", "using MoDi.App.Contracts.Channels; class AudioPlugin { }")]
    [InlineData("Lan", "using System.Net.Sockets; class LanConnection { }")]
    [InlineData("P2p", "using System.Net.Sockets; class P2pConnection { }")]
    [InlineData("Contract", "// No Avalonia.Controls or android.content.Context may escape.\ninterface IPlugin {}")]
    public void Allowed_dependency_fixture_passes(string role, string source) =>
        Assert.Empty(NextCoreDependencyPolicy.Violations(role, source));

    [Fact]
    public void Current_candidate_contract_trees_have_no_illegal_dependencies()
    {
        string[] roots = ["windows/MoDi.App.Contracts/Plugins", "windows/MoDi.App.Contracts/Transports",
            "windows/MoDi.App.Contracts/Channels", "android/core-contracts/src/main/kotlin/com/modi/connect/core/plugins",
            "android/core-contracts/src/main/kotlin/com/modi/connect/core/transports", "android/core-contracts/src/main/kotlin/com/modi/connect/core/channels"];
        foreach (var root in roots)
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve(root), "*", SearchOption.AllDirectories)
                     .Where(path => path.EndsWith(".cs") || path.EndsWith(".kt")))
            Assert.True(NextCoreDependencyPolicy.Violations("Contract", File.ReadAllText(file)).Count == 0,
                Path.GetRelativePath(RepositoryLayout.Root, file));
    }
}
