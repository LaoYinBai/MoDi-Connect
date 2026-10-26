using System.Text.RegularExpressions;
using Semver;

namespace MoDi.Plugin.Hosting;

/// <summary>Bounded NPM-style constraints via Semver, not App version comparison. Invalid input never grants compatibility.</summary>
public static class PluginVersionRange
{
    // Lexical guard only; operators and range semantics remain the mature library's responsibility.
    private static readonly Regex Token = new(@"\A(?:[<>=~^]{0,2}[vV]?(?:[0-9]+|[xX*])(?:\.(?:[0-9]+|[xX*])){0,2}(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?|[<>=~^]{1,2}|-|\|\|)\z");
    public static bool IsValidRange(string? range)
    {
        if (range is not { Length: > 0 and <= 256 } || range != range.Trim() || range.Any(char.IsControl) ||
            range.IndexOfAny(['!', '&', '[', ']', '(', ')']) >= 0 || Regex.IsMatch(range, @"(?<!\|)\|(?!\|)")) return false;
        if (Regex.Split(range, @"\s+").Any(part => !Token.IsMatch(part))) return false;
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
        if (!IsValidRange(range)) return false;
        try { return SemVersionRange.ParseNpm(range).Contains(SemVersion.Parse(version, SemVersionStyles.Strict)); }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException) { return false; }
    }
}
