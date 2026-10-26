using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginVersionRangeTests
{
    [Fact]
    public void Mature_range_solver_matches_shared_platform_vectors()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "scripts/architecture/nextcore2-version-range-vectors.tsv"))) root = root.Parent;
        Assert.NotNull(root);
        var lines = File.ReadAllLines(Path.Combine(root.FullName, "scripts/architecture/nextcore2-version-range-vectors.tsv"))
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        Assert.Equal(35, lines.Length);
        foreach (var line in lines)
        {
            var fields = line.Split('\t');
            Assert.True(PluginVersionRange.Matches(fields[0], fields[1]) == bool.Parse(fields[2]), line);
        }
        Assert.False(PluginVersionRange.Matches("", "1.2.3"));
        Assert.False(PluginVersionRange.Matches("*", "1.2.3\n"));
        foreach (var invalid in new[] { "not-a-range", ">=not-a-version", "1.2.3 garbage", "^1.0.0 || garbage" })
        {
            Assert.False(PluginVersionRange.IsValidRange(invalid), invalid);
            Assert.False(PluginVersionRange.Matches(invalid, "1.2.3"), invalid);
        }
    }
}
