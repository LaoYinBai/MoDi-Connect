namespace MoDi.Architecture.Tests;

public sealed class AudioPipelineBoundaryTests
{
    [Fact]
    public void Candidate_audio_computation_has_no_protocol_app_or_transport_dependency()
    {
        var project = ProjectFile.Load("windows/MoDi.Plugins.Audio/MoDi.Plugins.Audio.csproj");
        Assert.Empty(project.ProjectReferences); Assert.Equal("2.2.2", project.PackageVersion("Concentus")); Assert.Single(project.PackageReferences);
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Plugins.Audio/Pipeline"), "*.cs"))
        {
            var source = File.ReadAllText(file); Assert.Empty(NextCoreDependencyPolicy.Violations("Business", source));
            Assert.DoesNotContain("using MoDi.Protocol", source); Assert.DoesNotContain("using MoDi.Desktop", source); Assert.DoesNotContain("using MoDi.Core", source);
        }
    }
    [Fact]
    public void Android_candidate_encoder_has_no_app_platform_or_wire_imports()
    {
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/audio-pipeline/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file); Assert.Empty(NextCoreDependencyPolicy.Violations("Business", source));
            Assert.DoesNotContain("import android.", source); Assert.DoesNotContain("import com.modi.protocol", source); Assert.DoesNotContain("import com.modi.connect.core", source);
        }
    }
}
