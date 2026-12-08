using Concentus.Enums;
using Concentus.Structs;
using MoDi.Plugins.Audio.Output;
using MoDi.Plugins.Audio.Pipeline;
using Xunit;

namespace MoDi.Plugins.Audio.Tests;

public sealed class AudioPlaybackPipelineTests
{
    [Fact]
    public void Decoder_generations_reject_late_packets_and_first_frame_state_is_instance_owned()
    {
        var speaker = new Output(); var cable = new Output();
        using var pipeline = new AudioPlaybackPipeline(new(speaker, cable), new());
        var first = new List<long>(); pipeline.FirstFrameDecoded += (generation, _, _) => first.Add(generation);
        var packet = Packet(); var a = pipeline.Start(); Assert.True(pipeline.Accept(a, 0, packet)); Assert.True(pipeline.Accept(a, 1, packet));
        Assert.Single(first); pipeline.Stop(); var b = pipeline.Start(); Assert.NotEqual(a, b);
        Assert.False(pipeline.Accept(a, 2, packet)); Assert.True(pipeline.Accept(b, 0, packet));
        Assert.Equal(new[] { a, b }, first); Assert.Equal(3, pipeline.DecodedFrames);
    }
    [Fact]
    public void Legacy_session_reset_preserves_volume_and_rearms_first_frame_without_transport_access()
    {
        using var pipeline = new AudioPlaybackPipeline(new(new Output(), new Output()), new());
        pipeline.Volume = 0.25f; var events = 0; pipeline.FirstFrameDecoded += (_, _, _) => events++;
        var generation = pipeline.Start(); Assert.True(pipeline.Accept(generation, 0, Packet())); pipeline.ResetSession();
        Assert.Equal(0.25f, pipeline.Volume); Assert.True(pipeline.Accept(generation, 0, Packet())); Assert.Equal(2, events);
        pipeline.Stop(); Assert.False(pipeline.Accept(generation, 1, Packet()));
    }
    [Fact]
    public async Task Business_stop_joins_its_own_output_before_a_new_generation_is_allowed()
    {
        using var entered = new ManualResetEventSlim(); using var complete = new ManualResetEventSlim();
        var speaker = new Output { BeforeFeed = () => { entered.Set(); complete.Wait(); } };
        using var pipeline = new AudioPlaybackPipeline(new(speaker, new Output()), new(PreFillCount: 1));
        var generation = pipeline.Start(); pipeline.Accept(generation, 0, Packet());
        try
        {
            Assert.True(entered.Wait(10000)); var stopping = pipeline.StopAsync(); Assert.False(stopping.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => { pipeline.Start(); });
            complete.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(10)); pipeline.Start(); await pipeline.StopAsync();
        }
        finally { complete.Set(); await pipeline.StopAsync(); }
    }
    [Fact]
    public async Task Audio_timeout_clears_level_even_though_lifetime_decode_count_is_nonzero()
    {
        using var pipeline = new AudioPlaybackPipeline(new(new Output(), new Output()), new(TimeoutMs: 20));
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.AudioTimedOut += _ => timedOut.TrySetResult();
#pragma warning disable CS0618
        var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        var pcm = Enumerable.Range(0, 960).Select(index => (short)(12000 * Math.Sin(2 * Math.PI * 440 * index / 48000))).ToArray();
        var packet = new byte[4096]; var length = encoder.Encode(pcm, 0, pcm.Length, packet, 0, packet.Length);
#pragma warning restore CS0618
        var generation = pipeline.Start(); Assert.True(pipeline.Accept(generation, 0, packet.AsMemory(0, length))); Assert.True(pipeline.Rms > 0); Assert.True(pipeline.HasRecentAudio);
        await timedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(pipeline.DecodedFrames > 0); Assert.Equal(0, pipeline.Rms); Assert.False(pipeline.HasRecentAudio);
    }
    private static byte[] Packet()
    {
#pragma warning disable CS0618
        var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        var output = new byte[4096]; var count = encoder.Encode(new short[960], 0, 960, output, 0, output.Length); return output[..count];
#pragma warning restore CS0618
    }
    private sealed class Output : IAudioOutputLease
    {
        public Action? BeforeFeed;
        public bool IsReady => true;
        public bool Prepare() => true;
        public void Play() { }
        public void Stop() { }
        public void FeedPcm(ReadOnlySpan<float> pcm) => BeforeFeed?.Invoke();
        public void Release() { }
    }
}
