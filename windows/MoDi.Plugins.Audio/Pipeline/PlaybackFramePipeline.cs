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
namespace MoDi.Plugins.Audio.Pipeline;

/// <summary>Audio frame processing only: unchanged fade/PLC policy, independent of platform output and cadence.</summary>
public sealed class PlaybackFramePipeline
{
    private const int ColdStartFadeFrames = 100;
    private const int MaxPlcFrames = 25;
    private const int FadeOutFrames = 3;
    private readonly object _gate = new();
    private readonly JitterBuffer _jitterBuffer;
    private readonly Func<float[]?> _plc;
    private readonly Action<float[]> _output;
    private readonly Func<bool>? _speakerReady;
    private readonly Func<(long recv, long audio, long decOk, long decFail)>? _diagGetter;
    private readonly Action<string>? _diagnostic;
    private int _coldStartFrame, _fadeOutRemaining, _consecutivePlc;
    private bool _wasPlaying;
    private long _pullOkCount, _pullNullCount;
    private DateTime _diagLastLog = DateTime.UtcNow;
    public JitterBuffer Buffer => _jitterBuffer;
    public long PullOkCount => Interlocked.Read(ref _pullOkCount);
    public long PullNullCount => Interlocked.Read(ref _pullNullCount);
    public PlaybackFramePipeline(JitterBuffer buffer, Func<float[]?> plc, Action<float[]> output,
        Func<bool>? speakerReady = null, Func<(long recv, long audio, long decOk, long decFail)>? diagGetter = null,
        Action<string>? diagnostic = null)
    {
        _jitterBuffer = buffer; _plc = plc; _output = output;
        _speakerReady = speakerReady; _diagGetter = diagGetter; _diagnostic = diagnostic;
    }
    public void Reset()
    {
        lock (_gate) { _coldStartFrame = 0; _consecutivePlc = 0; _fadeOutRemaining = 0; _wasPlaying = false; }
    }
    public void RenderNextFrame() { lock (_gate) RenderCore(); }
    private void RenderCore()
    {
        var pcm = _jitterBuffer.Pull();
        if (pcm != null)
        {
            Interlocked.Increment(ref _pullOkCount);
            _consecutivePlc = 0;
            _wasPlaying = true;

            // 冷启动淡入：前 2 秒音量从 0 线性渐变到 1
            if (_coldStartFrame < ColdStartFadeFrames)
            {
                float gain = (float)(_coldStartFrame + 1) / ColdStartFadeFrames;
                for (int i = 0; i < pcm.Length; i++)
                    pcm[i] *= gain;
                _coldStartFrame++;
            }

            _output(pcm);
        }
        else if (_jitterBuffer.IsPrefilled && _consecutivePlc < MaxPlcFrames)
        {
            Interlocked.Increment(ref _pullNullCount);
            _consecutivePlc++;

            // 断流淡出：从音频→静音的过渡，防止爆音
            if (_wasPlaying)
            {
                _wasPlaying = false;
                _fadeOutRemaining = FadeOutFrames;
            }

            var plc = _plc();
            if (plc != null)
            {
                // 淡出期间逐渐降低音量
                if (_fadeOutRemaining > 0)
                {
                    float gain = (float)_fadeOutRemaining / FadeOutFrames;
                    for (int i = 0; i < plc.Length; i++)
                        plc[i] *= gain;
                    _fadeOutRemaining--;
                }
                _output(plc);
            }
        }
        else
        {
            Interlocked.Increment(ref _pullNullCount);
        }

        // 每 5 秒输出一次诊断统计
        if ((DateTime.UtcNow - _diagLastLog).TotalSeconds >= 5)
        {
            _diagLastLog = DateTime.UtcNow;
            var (recv, audio, decOk, decFail) = _diagGetter?.Invoke() ?? (0, 0, 0, 0);
            _diagnostic?.Invoke(
                $"[Diag] recv={recv} audio={audio} decOk={decOk} decFail={decFail} " +
                $"pullOk={Interlocked.Read(ref _pullOkCount)} pullNull={Interlocked.Read(ref _pullNullCount)} " +
                $"jbCount={_jitterBuffer.Count} prefilled={_jitterBuffer.IsPrefilled} " +
                $"speakerReady={(_speakerReady?.Invoke() ?? false)}");
        }
    }

}
