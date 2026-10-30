namespace MoDi.Plugins.Audio.Output;

/// <summary>An audio-instance usage, not the shared device provider. Lifecycle operations
/// affect only this usage. PCM is borrowed for the duration of FeedPcm and must not be retained.</summary>
public interface IAudioOutputLease
{
    bool IsReady { get; }
    bool Prepare();
    void Play();
    void Stop();
    void FeedPcm(ReadOnlySpan<float> pcm);
    void Release();
}
