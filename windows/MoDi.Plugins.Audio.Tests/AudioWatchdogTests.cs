using Xunit;
using Candidate = MoDi.Plugins.Audio.Pipeline.AudioWatchdog;

namespace MoDi.Plugins.Audio.Tests;

public sealed class AudioWatchdogTests
{
    [Fact]
    public async Task Timeout_fires_once_until_audio_arrives_then_rearms()
    {
        var clock = new Clock(); using var first = new ManualResetEventSlim(); using var second = new ManualResetEventSlim();
        using var watchdog = new Candidate(3000, clock); var count = 0;
        watchdog.OnTimeout += () => { if (Interlocked.Increment(ref count) == 1) first.Set(); else second.Set(); };
        watchdog.Start(); clock.Advance(TimeSpan.FromSeconds(4)); Assert.True(first.Wait(10000));
        await Task.Delay(600); Assert.Equal(1, count);
        watchdog.NotifyAudioReceived(); clock.Advance(TimeSpan.FromSeconds(4)); Assert.True(second.Wait(10000));
        await watchdog.StopAsync(); Assert.Equal(2, count);
    }
    [Fact]
    public async Task Stop_joins_the_timeout_observer_and_cancelled_wait_cannot_allow_a_new_generation()
    {
        var clock = new Clock(); using var entered = new ManualResetEventSlim(); using var complete = new ManualResetEventSlim();
        using var watchdog = new Candidate(3000, clock);
        watchdog.OnTimeout += () => { entered.Set(); complete.Wait(); };
        watchdog.Start(); clock.Advance(TimeSpan.FromSeconds(4));
        try
        {
            Assert.True(entered.Wait(10000)); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watchdog.StopAsync(cancelled.Token));
            Assert.Throws<InvalidOperationException>(() => { watchdog.Start(); });
            var stopping = watchdog.StopAsync(); Assert.False(stopping.IsCompleted);
            complete.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            watchdog.Start(); await watchdog.StopAsync();
        }
        finally { complete.Set(); await watchdog.StopAsync(); }
    }
    [Fact]
    public async Task Observer_failure_is_local_and_retained_instead_of_escaping_a_timer_callback()
    {
        var clock = new Clock(); using var watchdog = new Candidate(3000, clock);
        watchdog.OnTimeout += () => throw new IOException("injected observer failure");
        watchdog.Start(); clock.Advance(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAsync<IOException>(() => watchdog.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<IOException>(watchdog.LastFailure); await watchdog.StopAsync();
    }
    private sealed class Clock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }
}
