using NAudio.Wave;
using Xunit;

namespace MoDi.Plugins.Audio.Windows.Tests;

public sealed class NativeOutputLeaseTests
{
    [Fact]
    public void Native_factory_is_lazy_and_existing_PCM_format_buffer_and_bytes_are_preserved()
    {
        var player = new Player(); var created = 0;
        using var lease = new NativeAudioOutputLease(new(), _ => { created++; return player; });
        Assert.Equal(0, created); Assert.True(lease.Prepare()); Assert.Equal(1, created);
        Assert.Equal(48000, player.OutputWaveFormat.SampleRate); Assert.Equal(1, player.OutputWaveFormat.Channels);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, player.OutputWaveFormat.Encoding);
        var provider = Assert.IsType<BufferedWaveProvider>(player.Provider); Assert.Equal(TimeSpan.FromMilliseconds(100), provider.BufferDuration);
        lease.FeedPcm([0.5f, -0.25f]); var bytes = new byte[8]; Assert.Equal(8, provider.Read(bytes, 0, bytes.Length));
        Assert.Equal(0.5f, BitConverter.ToSingle(bytes, 0)); Assert.Equal(-0.25f, BitConverter.ToSingle(bytes, 4));
    }
    [Fact]
    public void A_missing_optional_device_returns_unavailable_without_creating_a_player()
    {
        using var lease = new NativeAudioOutputLease(new(), _ => null);
        Assert.False(lease.Prepare()); Assert.False(lease.IsReady);
    }
    [Fact]
    public void Failed_initialization_cleans_its_player_and_a_retry_remains_releasable()
    {
        var first = new Player { FailInit = true }; var second = new Player(); var calls = 0;
        using var lease = new NativeAudioOutputLease(new(), _ => calls++ == 0 ? first : second);
        Assert.False(lease.Prepare()); Assert.Equal(1, first.Disposes); Assert.False(lease.IsReady);
        Assert.True(lease.Prepare()); lease.Release(); Assert.Equal(1, second.Disposes); Assert.False(lease.IsReady);
    }
    [Fact]
    public void A_stop_failure_still_attempts_dispose_and_cannot_be_reported_as_success()
    {
        var player = new Player { FailStop = true }; var lease = new NativeAudioOutputLease(new(), _ => player);
        Assert.True(lease.Prepare()); Assert.ThrowsAny<Exception>(lease.Stop); Assert.ThrowsAny<Exception>(lease.Play);
        Assert.ThrowsAny<Exception>(lease.Release); Assert.Equal(1, player.Disposes);
        Assert.ThrowsAny<Exception>(lease.Release); Assert.Equal(1, player.Disposes);
    }
    [Fact]
    public void Releasing_one_usage_never_stops_another_player()
    {
        var first = new Player(); var second = new Player();
        using var a = new NativeAudioOutputLease(new(), _ => first); using var b = new NativeAudioOutputLease(new(), _ => second);
        Assert.True(a.Prepare()); Assert.True(b.Prepare()); a.Release(); b.Play(); b.FeedPcm([1f]);
        Assert.Equal(0, second.Stops); Assert.Equal(0, second.Disposes); Assert.Equal(1, second.Plays);
    }
    private sealed class Player : IWavePlayer
    {
        public IWaveProvider? Provider; public bool FailInit, FailStop; public int Stops, Disposes, Plays;
        public float Volume { get; set; } = 1f;
        public PlaybackState PlaybackState { get; private set; }
        public WaveFormat OutputWaveFormat => Provider!.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider provider) { Provider = provider; if (FailInit) throw new IOException("injected init failure"); }
        public void Play() { Plays++; PlaybackState = PlaybackState.Playing; }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() { Stops++; if (FailStop) throw new IOException("injected stop failure"); PlaybackState = PlaybackState.Stopped; }
        public void Dispose() => Disposes++;
    }
}
