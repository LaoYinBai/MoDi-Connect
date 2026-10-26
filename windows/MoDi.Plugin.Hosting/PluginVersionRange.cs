using System.Text.RegularExpressions;
using Semver;

namespace MoDi.Plugin.Hosting;

/// <summary>Bounded NPM-style constraints via Semver, not App version comparison. Invalid input never grants compatibility.</summary>
public static class PluginVersionRange
{
    public static bool IsValidRange(string? range)
    {
        if (range is not { Length: > 0 and <= 256 } || range != range.Trim() || range.Any(char.IsControl) ||
            range.IndexOfAny(['!', '&', '[', ']', '(', ')']) >= 0 || Regex.IsMatch(range, @"(?<!\|)\|(?!\|)")) return false;
        try { _ = SemVersionRange.ParseNpm(range); return true; }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { return false; }
    }
    public static bool Matches(string? range, string? version)
    {
        if (range is not { Length: > 0 and <= 256 } || version is not { Length: > 0 and <= 128 } ||
            range != range.Trim() || version != version.Trim() || range.Any(char.IsControl) || version.Any(char.IsControl) ||
            range.IndexOfAny(['!', '&', '[', ']', '(', ')']) >= 0 || Regex.IsMatch(range, @"(?<!\|)\|(?!\|)") ||
            !PluginPackageDeclaration.CanonicalVersion(version) || version.Split('-', '+')[0].Split('.').Any(part => !int.TryParse(part, out _)))
            return false;
        try { return SemVersionRange.ParseNpm(range).Contains(SemVersion.Parse(version, SemVersionStyles.Strict)); }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { return false; }
    }
}
