namespace MoDi.Plugins.Audio.Pipeline;

public sealed record AudioPlaybackSettings(int SampleRate = 48000, int Channels = 1, int FrameSize = 960,
    int TimeoutMs = 3000, int BufferCapacity = 24, int PreFillCount = 5);

/// <summary>Audio receiving business pipeline. Inputs are Opus plus an adapter-supplied sequence,
/// never a socket or wire packet. Local generation is correlation only, not Session authorization.
/// Observers must request lifecycle changes through their owner rather than synchronously joining themselves.</summary>
public sealed class AudioPlaybackPipeline : IDisposable
{
    private readonly object _lifecycle = new(), _state = new();
    private readonly AudioRouter _router;
    private readonly OpusDecodePipeline _decoder;
    private readonly JitterBuffer _buffer;
    private readonly PlaybackFramePipeline _frames;
    private readonly PlaybackScheduler _playback;
    private readonly AudioWatchdog _watchdog;
    private long _generation, _frameCount, _audioPackets, _decoded, _decodeFailed;
    private float _volume = 1f;
    private double _rms;
    private bool _running, _disposed, _recentAudio;
    private Task? _stopping, _completion;
    private Exception? _cleanupFailure;
    public event Action<long, uint, int>? FirstFrameDecoded;
    public event Action<long>? AudioTimedOut;
    public AudioPlaybackPipeline(AudioRouter router, AudioPlaybackSettings settings,
        Action<string, string>? diagnostic = null, Func<long>? receivedPackets = null)
    {
        _router = router;
        _decoder = new(settings.SampleRate, settings.Channels, settings.FrameSize, message => diagnostic?.Invoke("OpusDecode", message));
        _buffer = new(settings.BufferCapacity, settings.PreFillCount);
        _frames = new(_buffer, () => _decoder.DecodePlc(Volume), router.OnAudioFrame, () => router.IsCurrentOutputReady,
            () => (receivedPackets?.Invoke() ?? 0, Interlocked.Read(ref _audioPackets), DecodedFrames, Interlocked.Read(ref _decodeFailed)),
            message => diagnostic?.Invoke("Playback", message));
        _playback = new(_frames); _watchdog = new(settings.TimeoutMs);
        _watchdog.OnTimeout += Timeout;
    }
    public float Volume { get => Volatile.Read(ref _volume); set => Volatile.Write(ref _volume, Math.Clamp(value, 0, 2)); }
    public bool HasRecentAudio { get { lock (_state) return _running && _recentAudio; } }
    public double Rms => Volatile.Read(ref _rms);
    public long DecodedFrames => Interlocked.Read(ref _decoded);
    public Task Completion { get { lock (_state) return _completion ?? Task.CompletedTask; } }
    public bool IsCurrent(long generation) { lock (_state) return _running && _generation == generation; }
    public long Start()
    {
        lock (_state)
            if (_stopping is { IsCompleted: false }) throw new InvalidOperationException("Previous audio generation is still stopping");
        lock (_lifecycle)
        {
            long generation;
            lock (_state)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_cleanupFailure != null || _stopping is { IsCompleted: false }) throw new InvalidOperationException("Audio cleanup has not completed");
                if (_running) return _generation;
                _stopping = null; _completion = null; _generation = checked(_generation + 1); generation = _generation;
                _frameCount = 0; _recentAudio = false; Volatile.Write(ref _rms, 0); _decoder.ResetTracking(); _buffer.Reset(); _frames.Reset();
            }
            try
            {
                _watchdog.Start(); _playback.Start(); _router.RestartOutput();
                lock (_state)
                {
                    if (_stopping != null) throw new OperationCanceledException("Audio stopped during startup");
                    _running = true;
                    _completion = ObserveWorkers(_playback.Completion, _watchdog.Completion);
                    _ = _completion.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                return generation;
            }
            catch (Exception error)
            {
                bool cleanupHere;
                lock (_state) { _running = false; cleanupHere = _stopping == null; }
                if (cleanupHere) { try { StopComponents(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } }
                throw;
            }
        }
    }
    public bool Accept(long generation, uint sequence, ReadOnlyMemory<byte> opus)
    {
        bool first; int length;
        lock (_state)
        {
            if (!_running || generation != _generation) return false;
            Interlocked.Increment(ref _audioPackets);
            var bytes = opus.ToArray(); var fec = _decoder.TrackSequence(sequence);
            if (fec.HasValue) { var recovered = _decoder.DecodeFec(bytes, Volume); if (recovered != null) _buffer.Push(fec.Value, recovered); }
            var pcm = _decoder.Decode(bytes, Volume);
            if (pcm == null) { Interlocked.Increment(ref _decodeFailed); return false; }
            double sum = 0; foreach (var sample in pcm) sum += (double)sample * sample;
            Volatile.Write(ref _rms, pcm.Length == 0 ? 0 : Math.Sqrt(sum / pcm.Length));
            _recentAudio = true; Interlocked.Increment(ref _decoded); _buffer.Push(sequence, pcm);
            first = _frameCount == 0; _frameCount++; length = pcm.Length;
        }
        _watchdog.NotifyAudioReceivedIf(() => IsCurrent(generation));
        if (first) FirstFrameDecoded?.Invoke(generation, sequence, length);
        return true;
    }
    public void ResetSession()
    {
        lock (_lifecycle)
        {
            lock (_state) { _buffer.Reset(); _decoder.ResetTracking(); _frameCount = 0; _recentAudio = false; Volatile.Write(ref _rms, 0); }
            _frames.Reset();
            _watchdog.Reset(); _router.RestartOutput();
        }
    }
    private void Timeout()
    {
        long generation;
        lock (_state)
        {
            if (!_running) return;
            generation = _generation; _frameCount = 0; _recentAudio = false; Volatile.Write(ref _rms, 0); _buffer.Reset(); _decoder.ResetTracking();
        }
        AudioTimedOut?.Invoke(generation);
    }
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stopping;
        lock (_state)
        {
            _running = false; _recentAudio = false; Volatile.Write(ref _rms, 0);
            stopping = _stopping ??= Task.Run(() => { lock (_lifecycle) StopComponents(); });
        }
        return cancellationToken.CanBeCanceled ? stopping.WaitAsync(cancellationToken) : stopping;
    }
    private void StopComponents()
    {
        var failures = new List<Exception>();
        try { _watchdog.Stop(); } catch (Exception error) { failures.Add(error); }
        try { _playback.Stop(); } catch (Exception error) { failures.Add(error); }
        try { _router.Stop(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0) { _cleanupFailure = new AggregateException("Audio pipeline cleanup incomplete", failures); throw _cleanupFailure; }
    }
    private static async Task ObserveWorkers(Task playback, Task watchdog)
    {
        var finished = await Task.WhenAny(playback, watchdog).ConfigureAwait(false);
        await finished.ConfigureAwait(false);
    }
    public void Stop() => StopAsync().GetAwaiter().GetResult();
    public void Dispose()
    {
        Stop();
        lock (_lifecycle)
        {
            if (_disposed) return;
            _router.Dispose(); _watchdog.Dispose(); _playback.Dispose(); _disposed = true;
        }
    }
}
