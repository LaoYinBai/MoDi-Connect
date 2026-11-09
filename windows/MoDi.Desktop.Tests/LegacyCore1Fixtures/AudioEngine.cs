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
using System.Threading;
using MoDi.Core;
using MoDi.Protocol;
using MoDi.Core.Infrastructure;
using MoDi.Desktop.Diagnostics;
using MoDi.App.Contracts.Connectivity;
using MoDi.Desktop.Connectivity.Channels;
using MoDi.Plugins.Audio.Pipeline;

namespace MoDi.Desktop;

internal interface IAudioEngine : IDisposable
{
    event Action? OnFirstFrameDecoded;
    event Action? OnAudioTimeout;
    event Action<bool>? OnMicOutputChanged;
    event Action<string>? OnError;

    float Volume { get; set; }

    void Start();
    void Stop();
    void ResetSession();
    bool SetMode(AudioRouter.RouteMode mode);
}


/// <summary>Existing connection/approved codec adapter. Audio business work is owned by AudioPlaybackPipeline.
/// This compatibility entry is not the new protocol admission or an IPlugin implementation.</summary>
public sealed class AudioEngine : IAudioEngine
{
    private readonly AudioConfig _config;
    private readonly AudioRouter _router;
    private readonly AudioPlaybackPipeline _pipeline;
    private readonly ITransport? _transport;
    private readonly IPacketProtocol _protocol = new PacketHeaderCodec();
    private readonly object _lifecycle = new();
    private Action<ReadOnlyMemory<byte>>? _packetSubscription;
    private volatile bool _running;
    private long _pktRecvCount, _bindingGeneration;
    private bool _disposed;
    public const int SampleRate = 48000;
    public const int Channels = 1;
    public int FrameSize => _config.FrameSize;
    public AudioRouter Router => _router;
    public event Action? OnFirstFrameDecoded;
    public event Action? OnAudioTimeout;
    event Action<bool>? IAudioEngine.OnMicOutputChanged { add => _router.OnMicOutputChanged += value; remove => _router.OnMicOutputChanged -= value; }
    event Action<string>? IAudioEngine.OnError { add => _router.OnError += value; remove => _router.OnError -= value; }
    public float Volume { get => _pipeline.Volume; set => _pipeline.Volume = value; }

    public AudioEngine(ITransport? transport = null, IAudioRenderer? speaker = null, IAudioRenderer? cable = null, AudioConfig? config = null)
    {
        _config = config ?? AudioConfig.Default; _transport = transport;
        _router = new(speaker ?? new MoDi.Core.Adapters.SpeakerRenderer(), cable ?? new MoDi.Core.Adapters.CableRenderer(), _config);
        _pipeline = new(_router.Pipeline, new(SampleRate, Channels, FrameSize, _config.AudioTimeoutMs),
            (tag, message) => { if (tag == "OpusDecode") Log.E(tag, message); else Log.I(tag, message); },
            () => Interlocked.Read(ref _pktRecvCount));
        _pipeline.FirstFrameDecoded += (generation, sequence, length) =>
        {
            if (!_running || generation != Interlocked.Read(ref _bindingGeneration) || !_pipeline.IsCurrent(generation)) return;
            Log.I("AudioEngine", $"First decoded frame: seq={sequence}, pcmLen={length}"); OnFirstFrameDecoded?.Invoke();
        };
        _pipeline.AudioTimedOut += generation =>
        {
            if (_running && generation == Interlocked.Read(ref _bindingGeneration) && _pipeline.IsCurrent(generation)) OnAudioTimeout?.Invoke();
        };
    }
    public AudioEngine(IChannelDataPlane channel, TransportType transportType, IAudioRenderer? speaker = null, IAudioRenderer? cable = null, AudioConfig? config = null)
        : this(new ChannelTransportAdapter(channel, transportType), speaker, cable, config) { }

    public void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running) return;
            if (_transport == null) { Log.E("AudioEngine", "No ITransport provided, cannot start."); return; }
            var generation = _pipeline.Start(); Interlocked.Exchange(ref _bindingGeneration, generation); _running = true;
            _packetSubscription = data => OnPacketReceived(data, generation);
            _transport.PacketReceived += _packetSubscription;
            GlobalExceptionBoundary.Observe(_pipeline.Completion, "AudioEngine.Playback");
            GlobalExceptionBoundary.Observe(_transport.ConnectAsync(), "AudioEngine.TransportConnect");
        }
    }
    public void Stop()
    {
        lock (_lifecycle)
        {
            if (_disposed) return;
            _running = false;
            if (_transport != null && _packetSubscription != null) _transport.PacketReceived -= _packetSubscription;
            _packetSubscription = null;
            _pipeline.Stop();
            if (_transport != null) GlobalExceptionBoundary.Observe(_transport.DisconnectAsync(), "AudioEngine.TransportDisconnect");
        }
    }
    public void ResetSession()
    {
        lock (_lifecycle) { _pipeline.ResetSession(); Log.I("AudioEngine", "Session reset (new HELLO)"); }
    }
    bool IAudioEngine.SetMode(AudioRouter.RouteMode mode) => _router.SetMode(mode);
    public void Dispose()
    {
        lock (_lifecycle) { if (_disposed) return; Stop(); _pipeline.Dispose(); _disposed = true; GC.SuppressFinalize(this); }
    }
    private void OnPacketReceived(ReadOnlyMemory<byte> data, long generation)
    {
        if (!_running || !_pipeline.IsCurrent(generation)) return;
        Interlocked.Increment(ref _pktRecvCount);
        try
        {
            var packet = _protocol.Decode(data.Span);
            if (packet != null && packet.Value.Type == PacketType.Audio) _pipeline.Accept(generation, packet.Value.Sequence, packet.Value.Payload);
        }
        catch (Exception error) { Log.E("AudioEngine", $"OnPacketReceived error: {error.Message}"); }
    }
}
