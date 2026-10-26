namespace MoDi.Architecture.Tests;

public sealed class NextCoreSdkModuleTests
{
    [Fact]
    public void Android_sdk_is_an_independent_module_and_app_consumes_it_once()
    {
        Assert.True(File.Exists(RepositoryLayout.Resolve("android/core-contracts/build.gradle.kts")));
        var settings = File.ReadAllText(RepositoryLayout.Resolve("android/settings.gradle.kts"));
        var app = File.ReadAllText(RepositoryLayout.Resolve("android/app/build.gradle.kts"));
        Assert.Contains("include(\":core-contracts\")", settings);
        Assert.Contains("implementation(project(\":core-contracts\"))", app);
        Assert.False(Directory.Exists(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/core/plugins")));
        var sdk = File.ReadAllText(RepositoryLayout.Resolve("android/core-contracts/build.gradle.kts"));
        Assert.DoesNotContain("com.android", sdk);
        Assert.DoesNotContain("project(\":app\")", sdk);
    }
}
