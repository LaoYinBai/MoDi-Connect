namespace MoDi.Plugins.Audio.Pipeline;

/// <summary>One non-overlapping 20ms audio worker; Stop joins its actual output callback.
/// It never closes a transport or a shared output provider. Caller cancellation ends only its wait.</summary>
public sealed class PlaybackScheduler(PlaybackFramePipeline frames) : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly AsyncLocal<bool> _insideRender = new();
    private CancellationTokenSource? _cancellation;
    private Task? _loop, _stopping;
    private volatile bool _running;
    private Exception? _failure;
    public Exception? LastFailure => Volatile.Read(ref _failure);
    public Task Completion { get { lock (_gate) return _loop ?? Task.CompletedTask; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            if (_loop != null || _stopping is { IsCompleted: false })
                throw new InvalidOperationException("Previous playback owner has not stopped");
            _stopping = null; _failure = null; _running = true;
            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _loop = Task.Run(() => RunAsync(token));
            _ = _loop.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_insideRender.Value) throw new InvalidOperationException("Playback output cannot join its own callback");
        Task cleanup;
        lock (_gate)
        {
            _running = false;
            if (_stopping == null)
            {
                var loop = _loop; var cancellation = _cancellation;
                _stopping = Task.Run(() => StopCoreAsync(loop, cancellation));
            }
            cleanup = _stopping;
        }
        return cancellationToken.CanBeCanceled ? cleanup.WaitAsync(cancellationToken) : cleanup;
    }
    public void Stop() => StopAsync().GetAwaiter().GetResult();

    private async Task StopCoreAsync(Task? loop, CancellationTokenSource? cancellation)
    {
        if (cancellation != null) await cancellation.CancelAsync().ConfigureAwait(false);
        if (loop != null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (Exception) when (LastFailure != null) { /* Work failure is retained; termination was actually joined. */ }
        }
        cancellation?.Dispose();
        lock (_gate) { _loop = null; _cancellation = null; }
    }
    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_running) break;
                _insideRender.Value = true;
                try { frames.RenderNextFrame(); }
                finally { _insideRender.Value = false; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _failure = error; _running = false; throw; }
    }
    public void Dispose() => Stop();
    public ValueTask DisposeAsync() => new(StopAsync());
}
