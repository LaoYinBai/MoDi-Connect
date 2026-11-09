namespace MoDi.Architecture.Tests;

public sealed class AudioPipelineBoundaryTests
{
    [Fact]
    public void Windows_audio_business_root_has_no_runtime_platform_transport_or_wire_dependency()
    {
        var project = ProjectFile.Load("windows/MoDi.Plugins.Audio.Business/MoDi.Plugins.Audio.Business.csproj");
        Assert.Equal(2, project.ProjectReferences.Count);
        foreach (var reference in project.ProjectReferences)
            Assert.True(reference.Include.Contains("MoDi.App.Contracts/") || reference.Include.Contains("MoDi.Plugins.Audio/"));
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Plugins.Audio.Business"), "*.cs"))
        {
            var source = File.ReadAllText(file);
            foreach (var forbidden in new[] { "using MoDi.Runtime", "using MoDi.Desktop", "using MoDi.Transports", "using MoDi.Protocol", "using NAudio", "System.Net.Sockets" })
                Assert.DoesNotContain(forbidden, source);
        }
    }
    [Fact]
    public void Legacy_audio_entry_only_adapts_packets_to_the_transport_independent_business_pipeline()
    {
        var entry = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/AudioEngine.cs"));
        Assert.Contains("AudioPlaybackPipeline", entry);
        Assert.DoesNotContain("_decoder.TrackSequence", entry); Assert.DoesNotContain("new JitterBuffer", entry);
        Assert.DoesNotContain("new PlaybackScheduler", entry); Assert.DoesNotContain("new AudioWatchdog", entry);
        Assert.Contains("data => OnPacketReceived(data, generation)", entry);
    }
    [Fact]
    public void Windows_native_audio_outputs_are_platform_owned_without_host_or_wire_dependencies()
    {
        var native = ProjectFile.Load("windows/MoDi.Plugins.Audio.Windows/MoDi.Plugins.Audio.Windows.csproj");
        Assert.Equal("2.3.0", native.PackageVersion("NAudio")); Assert.Equal(2, native.ProjectReferences.Count);
        foreach (var reference in native.ProjectReferences)
            Assert.True(reference.Include.Contains("MoDi.Plugins.Audio/") || reference.Include.Contains("MoDi.Plugins.Audio.Business/"));
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("windows/MoDi.Plugins.Audio.Windows"), "*.cs"))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("using MoDi.Core", source); Assert.DoesNotContain("using MoDi.Desktop", source);
            Assert.DoesNotContain("using MoDi.Protocol", source); Assert.DoesNotContain("using MoDi.Transports", source);
        }
        foreach (var name in new[] { "Speaker", "Cable" })
        {
            var caller = File.ReadAllText(RepositoryLayout.Resolve($"windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/Core/Adapters/{name}Renderer.cs"));
            Assert.Contains("NativeAudioOutputFactory", caller); Assert.DoesNotContain("new WaveOutEvent", caller); Assert.DoesNotContain("new WasapiOut", caller);
        }
    }
    [Fact]
    public void Existing_capture_consumer_uses_the_audio_worker_instead_of_a_timed_fake_stop()
    {
        var caller = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/CaptureLoop.kt"));
        Assert.Contains("PcmCaptureLoop", caller); Assert.DoesNotContain("join(500)", caller);
        Assert.DoesNotContain("private fun singleLoop", caller); Assert.DoesNotContain("private fun mixLoop", caller);
        var mixer = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/AudioMixer.kt"));
        Assert.Contains("com.modi.connect.audio.pipeline.AudioMixer.mix", mixer); Assert.DoesNotContain("for (i in", mixer);
    }
    [Fact]
    public void Android_capture_services_and_existing_adapters_use_the_same_owned_native_input()
    {
        var factory = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin/com/modi/connect/audio/platform/AndroidPcmSourceFactory.kt"));
        Assert.Contains("CapturePcmSourceLease", factory);
        Assert.Contains("owner.androidProjection(request)", factory);
        Assert.Contains("owner.ensureAudioBinding(request)", factory);
        Assert.DoesNotContain("projection: MediaProjection", factory);
        foreach (var name in new[] { "Mic", "SystemAudio" })
        {
            var source = File.ReadAllText(RepositoryLayout.Resolve($"android/app/src/test/java/com/modi/connect/legacyfixtures/core/adapters/{name}CapturerAdapter.kt"));
            Assert.Contains("AndroidAudioCaptureInput", source);
            Assert.DoesNotContain("System.arraycopy", source);
        }
        var input = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin/com/modi/connect/audio/platform/AndroidAudioCaptureInput.kt"));
        Assert.DoesNotContain("import com.modi.connect.runtime", input); Assert.DoesNotContain("import com.modi.protocol", input);
        Assert.DoesNotContain("projection.stop", input);
    }
    [Fact]
    public void System_capture_and_durable_volume_recovery_are_owned_by_the_audio_platform_module()
    {
        var caller = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/SystemAudioCapturer.kt"));
        Assert.Contains("AndroidSystemAudioCapturer", caller);
        Assert.DoesNotContain("AudioRecord.Builder", caller); Assert.DoesNotContain("Handler(", caller);
        var native = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin/com/modi/connect/audio/platform/AndroidSystemAudioCapturer.kt"));
        Assert.Contains("AudioRecord.Builder", native);
        Assert.Contains("AndroidMediaMuteResources.acquire", native);
        Assert.DoesNotContain("recordBeforeMute(", native);
        Assert.Contains("MUTE_CLEANUP_PENDING", native);
        Assert.DoesNotContain("com.modi.connect.core.infrastructure", native);
        Assert.DoesNotContain("com.modi.protocol", native);
        var storage = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin/com/modi/connect/audio/platform/SharedPreferencesMuteRecoveryStore.kt"));
        Assert.Contains("\"modi_mute_recovery_v1\"", storage);
        Assert.DoesNotContain("com.modi.connect.core.infrastructure", storage);
        var appStore = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/main/java/com/modi/connect/audio/MuteRecoveryStore.kt"));
        Assert.DoesNotContain("class MuteRecoveryStore(", appStore);
    }
    [Fact]
    public void Existing_microphone_capture_calls_the_audio_platform_module()
    {
        var caller = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/MicrophoneCapturer.kt"));
        Assert.Contains("AndroidMicrophoneCapturer", caller);
        Assert.DoesNotContain("AudioRecord(", caller);
        Assert.DoesNotContain("class Hpf", caller);
        var native = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin/com/modi/connect/audio/platform/AndroidMicrophoneCapturer.kt"));
        Assert.Contains("AudioRecord(", native); Assert.Contains("class Hpf", native);
        Assert.DoesNotContain("com.modi.connect.core.infrastructure", native);
        Assert.DoesNotContain("com.modi.protocol", native);
        Assert.DoesNotContain("com.modi.connect.transports", native);
        var app = File.ReadAllText(RepositoryLayout.Resolve("android/app/build.gradle.kts"));
        Assert.Contains("implementation(project(\":audio-platform-android\"))", app);
    }
    [Fact]
    public void Audio_business_root_depends_on_public_contracts_and_its_pipeline_only()
    {
        var build = File.ReadAllText(RepositoryLayout.Resolve("android/audio-plugin/build.gradle.kts"));
        Assert.Contains("api(project(\":core-contracts\"))", build);
        Assert.Contains("api(project(\":audio-pipeline\"))", build);
        Assert.DoesNotContain("implementation(project(\":core-runtime\"))", build);
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/audio-plugin/src/main/kotlin"), "*.kt", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            Assert.Empty(NextCoreDependencyPolicy.Violations("Business", source));
            Assert.DoesNotContain("import com.modi.protocol", source);
            Assert.DoesNotContain("import android.", source);
            Assert.DoesNotContain("import com.modi.connect.runtime", source);
            Assert.DoesNotContain("PlatformFactory", source);
        }
    }
    [Fact]
    public void Existing_audio_consumers_call_the_isolated_modules_without_duplicating_the_codec()
    {
        var desktop = ProjectFile.Load("windows/MoDi.Desktop/MoDi.Desktop.csproj");
        Assert.Contains(desktop.ProjectReferences, reference => reference.Include.Replace('\\', '/').EndsWith("MoDi.Plugins.Audio/MoDi.Plugins.Audio.csproj", StringComparison.Ordinal));
        var decoder = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/OpusDecodePipeline.cs"));
        Assert.Contains("MoDi.Plugins.Audio.Pipeline.OpusDecodePipeline", decoder); Assert.DoesNotContain("new OpusDecoder", decoder); Assert.DoesNotContain("SequenceHelper", decoder);
        var jitter = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/JitterBuffer.cs"));
        Assert.Contains("MoDi.Plugins.Audio.Pipeline.JitterBuffer", jitter); Assert.DoesNotContain("SortedDictionary", jitter);
        var playback = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/PlaybackScheduler.cs"));
        Assert.Contains("MoDi.Plugins.Audio.Pipeline.PlaybackScheduler", playback);
        Assert.DoesNotContain("new Timer", playback); Assert.DoesNotContain("private void Tick", playback);
        var watchdog = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/AudioWatchdog.cs"));
        Assert.Contains("MoDi.Plugins.Audio.Pipeline.AudioWatchdog", watchdog); Assert.DoesNotContain("new Timer", watchdog);
        var router = File.ReadAllText(RepositoryLayout.Resolve("windows/MoDi.Desktop.Tests/LegacyCore1Fixtures/AudioRouter.cs"));
        Assert.Contains("MoDi.Plugins.Audio.Pipeline.AudioRouter", router); Assert.DoesNotContain("ApplyFade(", router);
        Assert.DoesNotContain("private bool EnsureSpeaker", router);
        var android = File.ReadAllText(RepositoryLayout.Resolve("android/app/build.gradle.kts")); Assert.Contains("implementation(project(\":audio-pipeline\"))", android);
        var encoder = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/AudioEncoder.kt"));
        Assert.Contains("PipelineEncoder", encoder); Assert.DoesNotContain("io.github.jaredmdobson", encoder); Assert.DoesNotContain("ByteBuffer", encoder);
        var sender = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/EncodeSender.kt"));
        Assert.Contains("pipeline.feed(pcm)", sender); Assert.DoesNotContain("enc.encodeFrame", sender);
        Assert.DoesNotContain("PcmFrameAssembler(", sender);
        var assembler = File.ReadAllText(RepositoryLayout.Resolve("android/app/src/test/java/com/modi/connect/legacyfixtures/audio/PcmFrameAssembler.kt"));
        Assert.DoesNotContain("System.arraycopy", assembler); Assert.Contains("com.modi.connect.audio.pipeline.PcmFrameAssembler", assembler);
    }
    [Fact]
    public void Projection_owner_platform_and_consent_probe_define_no_screen_or_audio_content_reader()
    {
        var build = File.ReadAllText(RepositoryLayout.Resolve("android/audio-platform-android/build.gradle.kts"));
        Assert.Contains("api(project(\":core-contracts\"))", build);
        Assert.DoesNotContain("project(\":app\")", build);
        foreach (var file in Directory.EnumerateFiles(RepositoryLayout.Resolve("android/audio-platform-android/src/main/kotlin"), "Projection*.kt", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("com.modi.protocol", source); Assert.DoesNotContain("com.modi.connect.transports", source);
            Assert.DoesNotContain("createVirtualDisplay", source); Assert.DoesNotContain("ImageReader", source); Assert.DoesNotContain("AudioRecord", source);
        }
        var manifest = File.ReadAllText(RepositoryLayout.Resolve("android/plugin-hosting/src/androidTest/AndroidManifest.xml"));
        Assert.Contains("FOREGROUND_SERVICE_MEDIA_PROJECTION", manifest); Assert.DoesNotContain("CAPTURE_VIDEO_OUTPUT", manifest);
        var probe = File.ReadAllText(RepositoryLayout.Resolve("android/plugin-hosting/src/androidTest/java/com/modi/connect/pluginhosting/ProjectionProbeService.kt"));
        Assert.DoesNotContain("createVirtualDisplay", probe); Assert.DoesNotContain("ImageReader", probe); Assert.DoesNotContain("AudioRecord(", probe);
    }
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
