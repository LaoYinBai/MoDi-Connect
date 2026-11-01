using System.Text.RegularExpressions;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public enum PluginSourceKind { GitHubRepository, NpmPackage, LocalFile }

/// <summary>Canonical user-selected source identity, NOT a cryptographic publisher-authenticity assertion.</summary>
public sealed record PluginSource
{
    private PluginSource(PluginSourceKind kind, string identity) { Kind = kind; Identity = identity; }
    public PluginSourceKind Kind { get; }
    public string Identity { get; }
    public static PluginSource Parse(string input)
    {
        if (input is not { Length: > 0 and <= 512 } || input != input.Trim() || input.Any(char.IsControl))
            throw new InvalidDataException("Invalid source identity");
        if (input == "local:import") return new(PluginSourceKind.LocalFile, input);
        if (input.StartsWith("npm:", StringComparison.Ordinal))
        {
            var name = input[4..];
            if (!Regex.IsMatch(name, @"\A(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*\z"))
                throw new InvalidDataException("Invalid npm package identity");
            return new(PluginSourceKind.NpmPackage, "npm:" + name);
        }
        // Validate the raw spelling before Uri can normalize dot segments or backslashes.
        if (!Regex.IsMatch(input, @"\Ahttps://github\.com(?::443)?/[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || input.Contains('%'))
            throw new InvalidDataException("Unsupported or ambiguous source identity");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!Regex.IsMatch(path, @"\A/[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+\z") || path.Split('/').Any(part => part is "." or "..") ||
            path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Expected a canonical repository URL");
        return new(PluginSourceKind.GitHubRepository, "https://github.com" + path.ToLowerInvariant());
    }
}

public sealed record InstalledPluginBinding(PluginId Id, string Publisher, PluginSource Source)
{
    public void ValidateReplacement(PluginPackageDeclaration package, PluginSource source)
    {
        if (package.Manifest.Id != Id || package.Manifest.Publisher != Publisher || source != Source)
            throw new InvalidDataException("Installed plugin publisher/source identity cannot be silently replaced");
    }
}

public enum PackageRiskStatus { NotReviewed, NoKnownRisk, RiskDetected, Rejected, Incomplete }

/// <summary>Evidence scoped to exact bytes/rules/tool coverage; never a safety certificate or isolation waiver.</summary>
public sealed class PackageRiskReview
{
    public PackageRiskReview(string packageSha256, string ruleVersion, string coverage, PackageRiskStatus status, IEnumerable<string> findings)
    {
        if (packageSha256 is not { Length: 64 } || !packageSha256.All(Uri.IsHexDigit) || !Enum.IsDefined(status) ||
            string.IsNullOrWhiteSpace(ruleVersion) || ruleVersion.Length > 128 || string.IsNullOrWhiteSpace(coverage) || coverage.Length > 512)
            throw new InvalidDataException("Invalid risk evidence identity");
        PackageSha256 = packageSha256.ToLowerInvariant(); RuleVersion = ruleVersion; Coverage = coverage; Status = status;
        var snapshot = findings.Take(129).ToArray();
        if (snapshot.Length > 128 || snapshot.Any(finding => string.IsNullOrEmpty(finding) || finding.Length > 1024))
            throw new InvalidDataException("Risk finding budget exceeded");
        Findings = Array.AsReadOnly(snapshot);
    }
    public string PackageSha256 { get; }
    public string RuleVersion { get; }
    public string Coverage { get; }
    public PackageRiskStatus Status { get; }
    public IReadOnlyList<string> Findings { get; }
    public bool RequiresInstallationIsolation => true;
    public bool RequiresOwnedResources => true;
    public bool ProvesMaliciousCodeIsolation => false;
    public void RequireBoundTo(string packageSha256)
    {
        if (!string.Equals(PackageSha256, packageSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Risk evidence does not describe this package");
    }
}
