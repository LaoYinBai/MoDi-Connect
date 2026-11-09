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
namespace MoDi.Desktop;

/// <summary>Existing API bridge to the audio-owned timeout policy and joined observer.</summary>
public sealed class AudioWatchdog : IDisposable
{
    private readonly MoDi.Plugins.Audio.Pipeline.AudioWatchdog _owner;
    public AudioWatchdog(int timeoutMs) => _owner = new(timeoutMs);
    public event Action? OnTimeout { add => _owner.OnTimeout += value; remove => _owner.OnTimeout -= value; }
    public void Start() => _owner.Start();
    public void Stop() => _owner.Stop();
    public void NotifyAudioReceived() => _owner.NotifyAudioReceived();
    public void Reset() => _owner.Reset();
    public void Dispose() => _owner.Dispose();
}
