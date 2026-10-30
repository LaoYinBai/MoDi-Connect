using Xunit;
using Candidate = MoDi.Plugins.Audio.Pipeline.JitterBuffer;
using Legacy = MoDi.Desktop.JitterBuffer;

namespace MoDi.Plugins.Audio.Tests;

public sealed class JitterParityTests
{
    [Theory]
    [InlineData(5, 3)]
    [InlineData(24, 5)]
    public void Reordering_gaps_duplicates_overflow_wraparound_and_reset_match_the_frozen_buffer(int capacity, int prefill)
    {
        var current = new Candidate(capacity, prefill); var baseline = new Legacy(capacity, prefill);
        foreach (var first in new uint[] { 0, uint.MaxValue - 3, 0x80000000 })
        {
            foreach (var offset in new uint[] { 0, 2, 1, 2, 3, 4, 130, 5, 6, 7, 8, 9, 10 })
            {
                var sequence = unchecked(first + offset);
                baseline.Push(sequence, [(float)sequence, offset]); current.Push(sequence, [(float)sequence, offset]);
                Assert.Equal(baseline.Pull(), current.Pull()); Equivalent(baseline, current);
            }
            for (var index = 0; index < 150; index++) { Assert.Equal(baseline.Pull(), current.Pull()); Equivalent(baseline, current); }
            baseline.Reset(); current.Reset(); Equivalent(baseline, current);
        }
    }
    private static void Equivalent(Legacy old, Candidate current)
    {
        Assert.Equal(old.Count, current.Count); Assert.Equal(old.IsPrefilled, current.IsPrefilled);
        Assert.Equal(old.UnderrunCount, current.UnderrunCount); Assert.Equal(old.OverflowCount, current.OverflowCount);
    }
}
