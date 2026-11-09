namespace MoDi.Architecture.Tests;

public sealed class AndroidUiBoundaryTests
{
    [Fact]
    public void Official_android_ui_builds_as_a_plugin_module_without_private_backend_or_transport_references()
    {
        var build = File.ReadAllText(RepositoryLayout.Resolve("android/ui-official/build.gradle.kts"));
        Assert.Contains("project(\":ui-android-contracts\")", build);
        Assert.DoesNotContain("project(\":app\")", build);
        var root = RepositoryLayout.Resolve("android/ui-official/src/main");
        foreach (var file in Directory.EnumerateFiles(root, "*.kt", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            foreach (var forbidden in new[] { "com.modi.connect.links", "com.modi.protocol", "com.modi.connect.core.infrastructure", "import com.modi.connect.R", "ui.runtime.MoDiRuntime" })
                Assert.DoesNotContain(forbidden, source);
        }
    }
    [Fact]
    public void Native_ui_root_consumes_public_profile_and_scanner_never_unbinds_other_users()
    {
        var root = File.ReadAllText(RepositoryLayout.Resolve("android/ui-official/src/main/kotlin/com/modi/connect/ui/hosting/OfficialAndroidUiPlugin.kt"));
        Assert.Contains(": IAndroidUiPlugin", root);
        var native = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/MainActivity.kt"));
        Assert.Contains("surface.Content()", native); Assert.DoesNotContain("MoDiTheme", native);
        var scanner = File.ReadAllText(RepositoryLayout.Resolve("android/ui-official/src/main/kotlin/com/modi/connect/ui/link/P2pScannerScreen.kt"));
        Assert.DoesNotContain("unbindAll", scanner);
        Assert.Contains("provider.unbind(preview, analysis)", scanner);
    }
    [Fact]
    public void Compose_borrows_a_process_backend_and_does_not_own_native_projection_or_backend_lifetime()
    {
        var ui = File.ReadAllText(RepositoryLayout.Resolve("android/ui-official/src/main/kotlin/com/modi/connect/ui/MoDiApp.kt"));
        Assert.DoesNotContain("MoDiRuntime(", ui); Assert.DoesNotContain("runtime.close()", ui);
        Assert.DoesNotContain("runtime.start()", ui); Assert.DoesNotContain("getMediaProjection(", ui);
        Assert.DoesNotContain("MediaProjectionService", ui); Assert.DoesNotContain("onRuntimeReady", ui);
        var activity = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/MainActivity.kt"));
        Assert.Contains("application as MoDiApplication", activity);
        var backend = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/ui/runtime/MoDiRuntime.kt"));
        Assert.DoesNotContain("ComponentActivity", backend);
        var profile = File.ReadAllText(RepositoryLayout.Resolve("android/ui-android-contracts/build.gradle.kts"));
        Assert.DoesNotContain("project(\":app\")", profile);
    }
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
        var backend = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/ui/runtime/MoDiRuntime.kt"));
        Assert.Contains(": IClientUiBackend", backend); Assert.DoesNotContain("mutableStateOf", backend);
        var ui = File.ReadAllText(RepositoryLayout.Resolve("android/ui-official/src/main/kotlin/com/modi/connect/ui/MoDiApp.kt"));
        Assert.Contains("backend.audioStates.collectAsState()", ui);
    }
}
