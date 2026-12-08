using System.Reflection;
using Xunit;
using Candidate = MoDi.Plugins.Audio.Pipeline;

namespace MoDi.Plugins.Audio.Tests;

public sealed class PlaybackPipelineTests
{
    [Fact]
    public void Fade_PLC_counters_and_reset_match_the_frozen_scheduler()
    {
        var oldBuffer = new MoDi.Desktop.JitterBuffer(24, 5); var nextBuffer = new Candidate.JitterBuffer(24, 5);
        var oldDecoder = new MoDi.Desktop.OpusDecodePipeline(48000, 1, 960);
        var nextDecoder = new Candidate.OpusDecodePipeline(48000, 1, 960);
        var output = new MoDi.Desktop.AudioRouter(); var actual = new List<float[]>();
        using var old = new MoDi.Desktop.PlaybackScheduler(oldBuffer, output, oldDecoder, () => 0.5f);
        var next = new Candidate.PlaybackFramePipeline(nextBuffer, () => nextDecoder.DecodePlc(0.5f), pcm => actual.Add(pcm.ToArray()));
        typeof(MoDi.Desktop.PlaybackScheduler).GetField("_running", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(old, true);
        var tick = typeof(MoDi.Desktop.PlaybackScheduler).GetMethod("Tick", BindingFlags.NonPublic | BindingFlags.Instance)!;
        for (var round = 0; round < 2; round++)
        {
            for (uint seq = 0; seq < 6; seq++) { oldBuffer.Push(seq, Enumerable.Repeat(1f, 960).ToArray()); nextBuffer.Push(seq, Enumerable.Repeat(1f, 960).ToArray()); }
            for (var frame = 0; frame < 140; frame++)
            {
                tick.Invoke(old, null); next.RenderNextFrame();
                Assert.Equal(old.PullOkCount, next.PullOkCount); Assert.Equal(old.PullNullCount, next.PullNullCount);
                Assert.Equal(output.Frames.Count, actual.Count);
                if (actual.Count > 0) Assert.Equal(output.Frames[^1], actual[^1]);
            }
            old.Reset(); next.Reset(); oldBuffer.Reset(); nextBuffer.Reset();
        }
    }

    [Fact]
    public async Task Cancelled_stop_waiter_does_not_release_the_running_output_or_allow_restart()
    {
        using var outputEntered = new ManualResetEventSlim(); using var outputCompleted = new ManualResetEventSlim();
        var buffer = new Candidate.JitterBuffer(5, 1); buffer.Push(0, [1f]);
        var frames = new Candidate.PlaybackFramePipeline(buffer, () => null, _ => { outputEntered.Set(); outputCompleted.Wait(); });
        using var loop = new Candidate.PlaybackScheduler(frames);
        loop.Start();
        try
        {
            Assert.True(outputEntered.Wait(10000)); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.StopAsync(cancelled.Token));
            Assert.Throws<InvalidOperationException>(() => { loop.Start(); });
            var stopping = loop.StopAsync(); Assert.False(stopping.IsCompleted);
            outputCompleted.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            loop.Start(); await loop.StopAsync();
        }
        finally { outputCompleted.Set(); await loop.StopAsync(); }
    }

    [Fact]
    public async Task Output_failure_is_local_observable_and_clean_stop_allows_explicit_restart()
    {
        var buffer = new Candidate.JitterBuffer(5, 1); buffer.Push(0, [1f]);
        var fail = true;
        using var loop = new Candidate.PlaybackScheduler(new(buffer, () => null, _ => { if (fail) throw new IOException("injected output failure"); }));
        loop.Start();
        await Assert.ThrowsAsync<IOException>(() => loop.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<IOException>(loop.LastFailure);
        await loop.StopAsync(); fail = false; loop.Start(); await loop.StopAsync(); Assert.Null(loop.LastFailure);
    }

    [Fact]
    public async Task Blocking_output_and_stop_of_one_instance_do_not_block_another_instance()
    {
        using var entered = new ManualResetEventSlim(); using var complete = new ManualResetEventSlim();
        var a = new Candidate.JitterBuffer(5, 1); a.Push(0, [1f]);
        var b = new Candidate.JitterBuffer(5, 1); b.Push(0, [1f]);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        using var first = new Candidate.PlaybackScheduler(new(a, () => null, _ => { entered.Set(); complete.Wait(); }));
        using var second = new Candidate.PlaybackScheduler(new(b, () => null, _ => { if (Interlocked.Increment(ref count) == 2) delivered.TrySetResult(); }));
        try
        {
            first.Start(); Assert.True(entered.Wait(10000)); var stopping = first.StopAsync(); Assert.False(stopping.IsCompleted);
            second.Start(); b.Push(1, [1f]); await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            complete.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(10)); await second.StopAsync();
        }
        finally { complete.Set(); await first.StopAsync(); await second.StopAsync(); }
    }
}
