using System.Text.Json;
using System.Text.RegularExpressions;

namespace MoDi.Architecture.Tests;

/// <summary>
/// Narrow source tripwire, not a compiler or malicious-code sandbox.
/// Project references/API metadata and runtime ownership tests remain separate gates.
/// </summary>
internal static class NextCoreDependencyPolicy
{
    private static readonly JsonDocument Policy = JsonDocument.Parse(File.ReadAllText(
        RepositoryLayout.Resolve("scripts/architecture/nextcore2-boundaries.json")));

    internal static IReadOnlyList<string> Violations(string role, string source)
    {
        var code = Regex.Replace(source, @"//[^\r\n]*|/\*[\s\S]*?\*/", string.Empty,
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var rules = Policy.RootElement.GetProperty("rules").EnumerateArray()
            .Where(rule => rule.GetProperty("role").GetString() == role).ToArray();
        if (rules.Length == 0) throw new ArgumentException("No architecture rule for role", nameof(role));
        return rules.SelectMany(rule => Regex.Matches(code, rule.GetProperty("forbidden").GetString()!,
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            .Select(match => match.Value)).ToArray();
    }
}
