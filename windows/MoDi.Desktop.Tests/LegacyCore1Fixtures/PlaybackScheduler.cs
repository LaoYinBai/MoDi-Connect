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
using System;
using MoDi.Core.Infrastructure;
namespace MoDi.Desktop;

/// <summary>Existing caller API. Audio frame state/cadence are owned by the isolated audio module.</summary>
public sealed class PlaybackScheduler : IDisposable
{
    private readonly JitterBuffer _buffer;
    private readonly MoDi.Plugins.Audio.Pipeline.PlaybackFramePipeline _frames;
    private readonly MoDi.Plugins.Audio.Pipeline.PlaybackScheduler _worker;
    public PlaybackScheduler(JitterBuffer jitterBuffer, AudioRouter router, OpusDecodePipeline decoder,
        Func<float> volumeGetter, Func<(long recv, long audio, long decOk, long decFail)>? diagGetter = null)
    {
        _buffer = jitterBuffer;
        _frames = new(jitterBuffer.Pipeline, () => decoder.DecodePlc(volumeGetter()), router.OnAudioFrame,
            () => router.IsSpeakerReady, diagGetter, message => Log.I("Playback", message));
        _worker = new(_frames);
    }
    public JitterBuffer Buffer => _buffer;
    public long PullOkCount => _frames.PullOkCount;
    public long PullNullCount => _frames.PullNullCount;
    public void Start() => _worker.Start();
    public void Stop() => _worker.Stop();
    public void Reset() => _frames.Reset();
    public void Push(uint seq, float[] pcm) => _buffer.Push(seq, pcm);
    public void ResetBuffer() => _buffer.Reset();
    public void Dispose() => _worker.Dispose();
}
