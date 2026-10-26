using System.Text.RegularExpressions;

namespace MoDi.App.Contracts.Plugins;

internal static class CanonicalPluginIdentifier
{
    private static readonly Regex Pattern = new(
        "\\A[a-z0-9]+(?:[._-][a-z0-9]+)*\\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IsValid(string? value) =>
        value is { Length: > 0 and <= 128 } && Pattern.IsMatch(value);
}
