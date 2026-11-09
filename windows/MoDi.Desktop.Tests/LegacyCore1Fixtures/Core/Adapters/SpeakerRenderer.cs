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
using System.Runtime.InteropServices;
using MoDi.Core.Infrastructure;
using MoDi.Desktop;
using MoDi.Plugins.Audio.Output;
using MoDi.Plugins.Audio.Windows;

namespace MoDi.Core.Adapters;

/// <summary>Existing platform API bridge; NAudio resources live in the isolated audio platform module.</summary>
public sealed class SpeakerRenderer : IAudioRenderer, IAudioOutputLease, IDisposable
{
    private NativeAudioOutputLease? _owner;
    private AudioConfig _settings = AudioConfig.Default;
    private float _volume = 1f;
    private bool _muted, _disposed;
    public bool IsReady => _owner?.IsReady == true;
    public bool Prepare(AudioConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _settings = config;
        if (_owner == null)
        {
            var settings = new WindowsAudioRenderSettings(config.SampleRate, config.BufferMs, config.WaveOutLatency, config.WasapiLatency);
            _owner = NativeAudioOutputFactory.Speaker(settings, message => Log.E("SpeakerRenderer", message));
            _owner.SetVolume(_volume); _owner.Mute(_muted);
        }
        return _owner.Prepare();
    }
    bool IAudioOutputLease.Prepare() => Prepare(_settings);
    public void Play() { if (!_disposed) _owner?.Play(); }
    public void Stop() => _owner?.Stop();
    public void SetVolume(float volume) { _volume = Math.Clamp(volume, 0f, 1f); _owner?.SetVolume(_volume); }
    public void Mute(bool muted) { _muted = muted; _owner?.Mute(muted); }
    public void FeedPcm(byte[] data, int offset, int count)
    {
        if (count % sizeof(float) != 0) throw new ArgumentException("PCM must contain complete float samples", nameof(count));
        FeedPcm(MemoryMarshal.Cast<byte, float>(data.AsSpan(offset, count)));
    }
    public void FeedPcm(ReadOnlySpan<float> pcm) => _owner?.FeedPcm(pcm);
    public void Release() { if (_disposed) return; _owner?.Release(); _disposed = true; }
    public void Dispose() => Release();
}
