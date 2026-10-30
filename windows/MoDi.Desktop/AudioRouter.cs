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
using System.Buffers;
using System.Runtime.InteropServices;
using MoDi.Core;
using MoDi.Plugins.Audio.Output;
namespace MoDi.Desktop;

/// <summary>Existing UI/caller API. Mode, PCM processing and owned output usage are audio-plugin implementation.</summary>
public sealed class AudioRouter : IDisposable
{
    public enum RouteMode { SpeakerOnly, MicOnly, Both, MicOnlySys }
    private readonly MoDi.Plugins.Audio.Pipeline.AudioRouter _owner;
    internal MoDi.Plugins.Audio.Pipeline.AudioRouter Pipeline => _owner;
    public Action<bool>? OnMicOutputChanged;
    public Action<string>? OnError;
    public AudioRouter(IAudioRenderer speaker, IAudioRenderer cable, AudioConfig? config = null)
    {
        var settings = config ?? AudioConfig.Default;
        _owner = new(new OutputUsage(speaker, settings), new OutputUsage(cable, settings));
        _owner.OnMicOutputChanged += value => OnMicOutputChanged?.Invoke(value);
        _owner.OnError += message => OnError?.Invoke(message);
    }
    public RouteMode Mode => (RouteMode)_owner.Mode;
    public bool IsOutputToMic => _owner.IsOutputToMic;
    public bool IsSpeakerReady => _owner.IsSpeakerReady;
    public void Start() => _owner.Start();
    public bool SetMode(RouteMode mode) => _owner.SetMode((MoDi.Plugins.Audio.Pipeline.AudioRouter.RouteMode)mode);
    public void OnAudioFrame(float[] pcm) => _owner.OnAudioFrame(pcm);
    public void Stop() => _owner.Stop();
    public void RestartOutput() => _owner.RestartOutput();
    public void Dispose() => _owner.Dispose();

    // Temporary native-port bridge. Each renderer was created for this AudioEngine, never a global device provider.
    private sealed class OutputUsage(IAudioRenderer renderer, AudioConfig config) : IAudioOutputLease
    {
        public bool IsReady => renderer.IsReady;
        public bool Prepare() => renderer.Prepare(config);
        public void Play() => renderer.Play();
        public void Stop() => renderer.Stop();
        public void Release() => renderer.Release();
        public void FeedPcm(ReadOnlySpan<float> pcm)
        {
            if (renderer is IAudioOutputLease direct) { direct.FeedPcm(pcm); return; }
            var bytes = MemoryMarshal.AsBytes(pcm); var buffer = ArrayPool<byte>.Shared.Rent(bytes.Length);
            try { bytes.CopyTo(buffer); renderer.FeedPcm(buffer, 0, bytes.Length); }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}
