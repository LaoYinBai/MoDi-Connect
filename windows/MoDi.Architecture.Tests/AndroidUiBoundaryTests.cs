namespace MoDi.Architecture.Tests;

public sealed class AndroidUiBoundaryTests
{
    [Fact]
    public void Client_ui_contracts_build_independently_without_android_app_transport_or_wire()
    {
        var build = File.ReadAllText(RepositoryLayout.Resolve("android/ui-client-contracts/build.gradle.kts"));
        Assert.Contains("api(project(\":core-contracts\"))", build);
        Assert.DoesNotContain("com.android", build); Assert.DoesNotContain("project(\":app\")", build);
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/ui-client-contracts/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("import android.", source); Assert.DoesNotContain("import androidx.", source);
            Assert.DoesNotContain("com.modi.protocol", source); Assert.DoesNotContain("com.modi.connect.links", source);
        }
        var backend = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/ui/runtime/MoDiRuntime.kt"));
        Assert.Contains(": IClientUiBackend", backend); Assert.DoesNotContain("mutableStateOf", backend);
        var ui = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/ui/MoDiApp.kt"));
        Assert.Contains("backend.audioStates.collectAsState()", ui);
    }
}
