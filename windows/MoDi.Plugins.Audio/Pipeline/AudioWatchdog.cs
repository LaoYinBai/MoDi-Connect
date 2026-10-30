namespace MoDi.Plugins.Audio.Pipeline;

/// <summary>Audio timeout policy and its own joined 500ms observer. No link or Session authority.</summary>
public sealed class AudioWatchdog : IDisposable, IAsyncDisposable
{
    private readonly object _control = new(), _clockGate = new();
    private readonly int _timeoutMs;
    private readonly TimeProvider _clock;
    private readonly AudioPeriodicWorker _worker;
    private long _lastAudioTicks;
    private bool _fired;
    private volatile bool _enabled;
    public event Action? OnTimeout;
    public Exception? LastFailure => _worker.LastFailure;
    public Task Completion => _worker.Completion;
    public AudioWatchdog(int timeoutMs, TimeProvider? clock = null)
    {
        _timeoutMs = timeoutMs; _clock = clock ?? TimeProvider.System;
        _worker = new(TimeSpan.FromMilliseconds(500), Check);
    }
    public void Start()
    {
        lock (_control)
        {
            if (_enabled && _worker.IsRunning) return;
            _worker.Start();
            lock (_clockGate) { _fired = false; _lastAudioTicks = _clock.GetUtcNow().UtcDateTime.Ticks; }
            _enabled = true;
        }
    }
    public void NotifyAudioReceived() => Reset();
    internal void NotifyAudioReceivedIf(Func<bool> stillCurrent)
    {
        lock (_clockGate)
        {
            if (!stillCurrent()) return;
            _fired = false; _lastAudioTicks = _clock.GetUtcNow().UtcDateTime.Ticks;
        }
    }
    public void Reset()
    {
        lock (_clockGate) { _fired = false; _lastAudioTicks = _clock.GetUtcNow().UtcDateTime.Ticks; }
    }
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_control) { _enabled = false; return _worker.StopAsync(cancellationToken); }
    }
    public void Stop() => StopAsync().GetAwaiter().GetResult();
    private void Check()
    {
        if (!_enabled) return;
        lock (_clockGate)
        {
            if (!_enabled || _fired) return;
            if (TimeSpan.FromTicks(_clock.GetUtcNow().UtcDateTime.Ticks - _lastAudioTicks).TotalMilliseconds > _timeoutMs)
            {
                _fired = true;
                OnTimeout?.Invoke();
            }
        }
    }
    public void Dispose() => Stop();
    public ValueTask DisposeAsync() => new(StopAsync());
}
