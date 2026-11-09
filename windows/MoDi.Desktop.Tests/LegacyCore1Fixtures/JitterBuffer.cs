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

/// <summary>Caller-preserving migration seam; queue, thresholds and counters are audio-owned.</summary>
public sealed class JitterBuffer
{
    internal MoDi.Plugins.Audio.Pipeline.JitterBuffer Pipeline { get; }
    public JitterBuffer(int capacity = 5, int preFillCount = 3) =>
        Pipeline = new(capacity, preFillCount, (level, message) =>
        {
            if (level == "warning") Log.W("JitterBuffer", message); else Log.I("JitterBuffer", message);
        });
    public int UnderrunCount => Pipeline.UnderrunCount;
    public int OverflowCount => Pipeline.OverflowCount;
    public int Count => Pipeline.Count;
    public bool IsPrefilled => Pipeline.IsPrefilled;
    public void Push(uint seq, float[] pcm) => Pipeline.Push(seq, pcm);
    public float[]? Pull() => Pipeline.Pull();
    public void Reset() => Pipeline.Reset();
}
