namespace MoDi.Plugins.Audio.Output;

/// <summary>Scoped lazy creation. The returned output has native per-usage guards and is released with this
/// factory's service scope. Span-based PCM calls stay on the direct audio path, outside reflection proxies.</summary>
public interface IAudioOutputFactory
{
    Task<IAudioOutputLease> OpenAsync(CancellationToken cancellationToken);
}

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
