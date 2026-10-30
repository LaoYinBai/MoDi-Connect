/*
 * MoDi Connect - Cross-device interconnection protocol
 * Copyright (C) 2026 Silvite
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
using MoDi.Core.Infrastructure;
namespace MoDi.Desktop;

/// <summary>Temporary caller-preserving migration seam. Codec state/algorithm live exclusively in the audio module.</summary>
public sealed class OpusDecodePipeline
{
    private readonly MoDi.Plugins.Audio.Pipeline.OpusDecodePipeline _pipeline;
    public OpusDecodePipeline(int sampleRate, int channels, int frameSize) =>
        _pipeline = new(sampleRate, channels, frameSize, message => Log.E("OpusDecode", message));
    public long LostFrames => _pipeline.LostFrames;
    public long FecRecovered => _pipeline.FecRecovered;
    public float[]? Decode(byte[] opus, float volume) => _pipeline.Decode(opus, volume);
    public float[]? DecodeFec(byte[] opus, float volume) => _pipeline.DecodeFec(opus, volume);
    public float[]? DecodePlc(float volume) => _pipeline.DecodePlc(volume);
    public uint? TrackSequence(uint seq) => _pipeline.TrackSequence(seq);
    public void ResetTracking() => _pipeline.ResetTracking();
}