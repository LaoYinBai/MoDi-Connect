using System.Buffers;
using System.Runtime.InteropServices;
using MoDi.Plugins.Audio.Output;
using NAudio.Wave;

namespace MoDi.Plugins.Audio.Windows;

public sealed record WindowsAudioRenderSettings(int SampleRate = 48000, int BufferMs = 100, int WaveOutLatency = 100, int WasapiLatency = 50);

/// <summary>One NAudio client, owned by one audio usage. No shared device provider or host state is exposed.
/// The factory is lazy, permitting capability discovery without opening a device.</summary>
public sealed class NativeAudioOutputLease(WindowsAudioRenderSettings settings,
    Func<WindowsAudioRenderSettings, IWavePlayer?> createPlayer, Action<string>? diagnostic = null) : IAudioOutputLease, IDisposable
{
    private readonly object _gate = new();
    private IWavePlayer? _output;
    private BufferedWaveProvider? _buffer;
    private bool _disposed, _muted;
    private float _volume = 1f;
    private Exception? _operationFailure, _releaseFailure;
    public bool IsReady { get { lock (_gate) return !_disposed && _operationFailure == null && _releaseFailure == null && _output != null; } }
    public bool Prepare()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_operationFailure != null || _releaseFailure != null) return false;
            if (_output != null) return true;
            try
            {
                _output = createPlayer(settings);
                if (_output == null) return false;
                _buffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(settings.SampleRate, 1))
                { BufferDuration = TimeSpan.FromMilliseconds(settings.BufferMs), DiscardOnBufferOverflow = true };
                _output.Init(_buffer);
                return true;
            }
            catch (Exception error)
            {
                var failures = Cleanup();
                if (failures.Count > 0) _releaseFailure = new AggregateException(new[] { error }.Concat(failures));
                diagnostic?.Invoke($"Prepare failed: {error.Message}");
                return false;
            }
        }
    }
    public void Play() { lock (_gate) { EnsureUsable(); _output?.Play(); } }
    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { _output?.Stop(); } catch (Exception error) { _operationFailure = error; throw; }
        }
    }
    public void SetVolume(float volume)
    {
        lock (_gate) { EnsureUsable(); _volume = Math.Clamp(volume, 0f, 1f); if (_output != null) _output.Volume = _muted ? 0f : _volume; }
    }
    public void Mute(bool muted)
    {
        lock (_gate) { EnsureUsable(); _muted = muted; if (_output != null) _output.Volume = muted ? 0f : _volume; }
    }
    public void FeedPcm(ReadOnlySpan<float> pcm)
    {
        lock (_gate)
        {
            EnsureUsable(); if (_buffer == null) return;
            var bytes = MemoryMarshal.AsBytes(pcm); var copy = ArrayPool<byte>.Shared.Rent(bytes.Length);
            try { bytes.CopyTo(copy); _buffer.AddSamples(copy, 0, bytes.Length); }
            finally { ArrayPool<byte>.Shared.Return(copy); }
        }
    }
    public void Release()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_releaseFailure != null) throw _releaseFailure;
            var failures = Cleanup();
            if (failures.Count > 0) { _releaseFailure = new AggregateException("Native audio output release incomplete", failures); throw _releaseFailure; }
            _disposed = true;
        }
    }
    private List<Exception> Cleanup()
    {
        var failures = new List<Exception>();
        try { _output?.Stop(); } catch (Exception error) { failures.Add(error); }
        try { _output?.Dispose(); } catch (Exception error) { failures.Add(error); }
        if (failures.Count == 0) { _output = null; _buffer = null; }
        return failures;
    }
    private void EnsureUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_operationFailure != null || _releaseFailure != null) throw new InvalidOperationException("Native output cleanup has not completed");
    }
    public void Dispose() => Release();
}
