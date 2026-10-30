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
            Assert.True(entered.Wait(3000)); var stopping = pipeline.StopAsync(); Assert.False(stopping.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => { pipeline.Start(); });
            complete.Set(); await stopping.WaitAsync(TimeSpan.FromSeconds(3)); pipeline.Start(); await pipeline.StopAsync();
        }
        finally { complete.Set(); await pipeline.StopAsync(); }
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
