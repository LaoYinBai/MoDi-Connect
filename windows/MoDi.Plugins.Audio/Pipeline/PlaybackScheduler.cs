namespace MoDi.Plugins.Audio.Pipeline;

/// <summary>One audio-owned 20ms playback cadence. Stop joins only this output worker.</summary>
public sealed class PlaybackScheduler(PlaybackFramePipeline frames) : IDisposable, IAsyncDisposable
{
    private readonly AudioPeriodicWorker _worker = new(TimeSpan.FromMilliseconds(20), frames.RenderNextFrame);
    public Exception? LastFailure => _worker.LastFailure;
    public Task Completion => _worker.Completion;
    public void Start() => _worker.Start();
    public void Stop() => _worker.Stop();
    public Task StopAsync(CancellationToken cancellationToken = default) => _worker.StopAsync(cancellationToken);
    public void Dispose() => _worker.Dispose();
    public ValueTask DisposeAsync() => _worker.DisposeAsync();
}
