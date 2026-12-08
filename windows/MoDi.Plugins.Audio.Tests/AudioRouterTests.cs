using Xunit;
using Candidate = MoDi.Plugins.Audio.Pipeline.AudioRouter;
using Legacy = MoDi.AudioBaseline.AudioRouter;
using MoDi.Plugins.Audio.Output;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MoDi.Plugins.Audio.Tests;

public sealed class AudioRouterTests
{
    [Fact]
    public void Both_output_restart_cannot_start_one_usage_before_the_other_has_stopped()
    {
        var speaker = new Output(); var cable = new Output(); using var router = new Candidate(speaker, cable);
        Assert.True(router.SetMode(Candidate.RouteMode.Both)); var plays = speaker.Plays;
        cable.FailStop = true;
        Assert.ThrowsAny<Exception>(() => router.RestartOutput());
        Assert.Equal(plays, speaker.Plays);
        Assert.ThrowsAny<Exception>(() => router.RestartOutput());
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void Existing_modes_fade_and_notifications_match_the_frozen_router(int mode)
    {
        var oldSpeaker = new Output(); var oldCable = new Output(); var speaker = new Output(); var cable = new Output();
        using var old = new Legacy(oldSpeaker, oldCable); using var next = new Candidate(speaker, cable);
        var expectedEvents = new List<bool>(); var actualEvents = new List<bool>();
        old.OnMicOutputChanged += expectedEvents.Add; next.OnMicOutputChanged += actualEvents.Add;
        old.Start(); next.Start(); Assert.Equal(old.SetMode((Legacy.RouteMode)mode), next.SetMode((Candidate.RouteMode)mode));
        for (var frame = 0; frame < 4; frame++)
        {
            var pcm = Enumerable.Range(0, 960).Select(index => (index % 13 - 6) / 10f).ToArray();
            old.OnAudioFrame(pcm.ToArray()); next.OnAudioFrame(pcm.ToArray());
        }
        Assert.Equal(expectedEvents, actualEvents); Assert.Equal((int)old.Mode, (int)next.Mode);
        Compare(oldSpeaker, speaker); Compare(oldCable, cable);
    }
    [Fact]
    public void Missing_optional_cable_keeps_the_existing_business_mode_fallback()
    {
        var oldSpeaker = new Output(); var oldCable = new Output { CanPrepare = false };
        var speaker = new Output(); var cable = new Output { CanPrepare = false };
        using var old = new Legacy(oldSpeaker, oldCable); using var next = new Candidate(speaker, cable);
        var expected = new List<string>(); var actual = new List<string>(); old.OnError += expected.Add; next.OnError += actual.Add;
        old.Start(); next.Start(); Assert.False(old.SetMode(Legacy.RouteMode.MicOnly)); Assert.False(next.SetMode(Candidate.RouteMode.MicOnly));
        Assert.Equal(expected, actual); Assert.Equal((int)old.Mode, (int)next.Mode); Compare(oldSpeaker, speaker); Compare(oldCable, cable);
    }
    [Fact]
    public void Stop_failure_attempts_both_owned_outputs_and_forbids_replacement()
    {
        var speaker = new Output { FailStop = true }; var cable = new Output(); var router = new Candidate(speaker, cable);
        router.Start(); Assert.ThrowsAny<Exception>(() => router.SetMode(Candidate.RouteMode.Both));
        Assert.Equal(1, cable.Stops); Assert.ThrowsAny<Exception>(() => router.Start()); Assert.False(router.SetMode(Candidate.RouteMode.MicOnly));
        router.Dispose();
    }
    [Fact]
    public void Release_failure_cannot_skip_the_other_usage_or_report_disposed_success()
    {
        var speaker = new Output { FailRelease = true }; var cable = new Output(); var router = new Candidate(speaker, cable);
        Assert.ThrowsAny<Exception>(() => router.Dispose()); Assert.Equal(1, speaker.Releases); Assert.Equal(1, cable.Releases);
        Assert.ThrowsAny<Exception>(() => router.Dispose()); Assert.ThrowsAny<Exception>(() => router.Start());
    }
    [Fact]
    public async Task Stop_waits_for_owned_output_write_before_touching_output_lifecycle()
    {
        using var entered = new ManualResetEventSlim(); using var complete = new ManualResetEventSlim();
        var speaker = new Output { BeforeFeed = () => { entered.Set(); complete.Wait(); } }; var cable = new Output();
        using var router = new Candidate(speaker, cable); router.Start();
        var writing = Task.Run(() => router.OnAudioFrame([1f]));
        try
        {
            Assert.True(entered.Wait(10000)); using var attempting = new ManualResetEventSlim();
            var stopping = Task.Run(() => { attempting.Set(); router.Stop(); }); Assert.True(attempting.Wait(10000));
            await Assert.ThrowsAsync<TimeoutException>(() => stopping.WaitAsync(TimeSpan.FromMilliseconds(50)));
            Assert.Equal(0, speaker.Stops);
            complete.Set(); await writing.WaitAsync(TimeSpan.FromSeconds(10)); await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, speaker.Stops);
        }
        finally { complete.Set(); await writing; }
    }
    private static void Compare(Output old, Output next)
    {
        Assert.Equal(old.Plays, next.Plays); Assert.Equal(old.Stops, next.Stops); Assert.Equal(old.Frames.Count, next.Frames.Count);
        for (var index = 0; index < old.Frames.Count; index++) Assert.Equal(old.Frames[index], next.Frames[index]);
    }
    private sealed class Output : IAudioOutputLease, MoDi.Core.IAudioRenderer
    {
        public bool CanPrepare = true, FailStop, FailRelease;
        public Action? BeforeFeed;
        public bool IsReady { get; private set; }
        public int Plays, Stops, Releases;
        public List<float[]> Frames { get; } = [];
        public bool Prepare() { IsReady = CanPrepare; return IsReady; }
        public bool Prepare(MoDi.AudioBaseline.AudioConfig config) => Prepare();
        public void Play() => Plays++;
        public void Stop() { Stops++; if (FailStop) throw new IOException("injected stop failure"); }
        public void Release() { Releases++; if (FailRelease) throw new IOException("injected release failure"); IsReady = false; }
        public void FeedPcm(ReadOnlySpan<float> pcm) { BeforeFeed?.Invoke(); Frames.Add(pcm.ToArray()); }
        public void FeedPcm(byte[] data, int offset, int count) { var pcm = new float[count / sizeof(float)]; Buffer.BlockCopy(data, offset, pcm, 0, count); FeedPcm(pcm); }
    }
}
