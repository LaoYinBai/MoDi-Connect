using Concentus.Enums;
using Concentus.Structs;
using Xunit;
using Candidate = MoDi.Plugins.Audio.Pipeline.OpusDecodePipeline;
using Legacy = MoDi.Desktop.OpusDecodePipeline;

namespace MoDi.Plugins.Audio.Tests;

public sealed class DecoderParityTests
{
    [Fact]
    public void Sequence_gaps_duplicates_wraparound_and_reset_match_the_existing_algorithm()
    {
        var candidate = new Candidate(48000, 1, 960); var legacy = new Legacy(48000, 1, 960);
        foreach (uint sequence in new uint[] { 0, 1, 3, 3, 10, 9, uint.MaxValue - 1, uint.MaxValue, 0, 2 })
        {
            Assert.Equal(legacy.TrackSequence(sequence), candidate.TrackSequence(sequence)); Assert.Equal(legacy.LostFrames, candidate.LostFrames);
        }
        candidate.ResetTracking(); legacy.ResetTracking(); Assert.Equal(legacy.TrackSequence(100), candidate.TrackSequence(100)); Assert.Equal(legacy.LostFrames, candidate.LostFrames);
    }
    [Fact]
    public void Actual_Opus_decode_gain_FEC_and_PLC_match_the_existing_pipeline()
    {
#pragma warning disable CS0618
        var encoder = new OpusEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_AUDIO) { Bitrate = 128000 };
#pragma warning restore CS0618
        var candidate = new Candidate(48000, 1, 960); var legacy = new Legacy(48000, 1, 960);
        var pcm = new short[960]; for (var index = 0; index < pcm.Length; index++) pcm[index] = (short)(Math.Sin(index * Math.PI / 48) * 3000);
        var buffer = new byte[4096];
#pragma warning disable CS0618
        var count = encoder.Encode(pcm, 0, pcm.Length, buffer, 0, buffer.Length);
#pragma warning restore CS0618
        var packet = buffer[..count];
        Assert.Equal(legacy.Decode(packet, 0.5f), candidate.Decode(packet, 0.5f));
        Assert.Equal(legacy.DecodeFec(packet, 0.5f), candidate.DecodeFec(packet, 0.5f)); Assert.Equal(legacy.FecRecovered, candidate.FecRecovered);
        Assert.Equal(legacy.DecodePlc(0.5f), candidate.DecodePlc(0.5f));
    }
}
