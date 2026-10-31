namespace MoDi.App.Contracts;

public enum PluginRiskReviewStatus { Unavailable, NotReviewed, NoKnownRisk, RiskDetected, Rejected, Incomplete }
public enum PluginIsolationSupport { Unverified, NotProvided, Supported }

/// <summary>Host-provided evidence for the selected package, never claims from a plugin manifest.
/// Installation, cooperative resource ownership and malicious-code security isolation are independent.</summary>
public sealed record PluginSafetySnapshot(
    PluginRiskReviewStatus Status,
    string Coverage,
    string RuleVersion,
    IReadOnlyList<string> Findings,
    PluginIsolationSupport InstallationIsolation = PluginIsolationSupport.Unverified,
    PluginIsolationSupport ResourceOwnership = PluginIsolationSupport.Unverified,
    PluginIsolationSupport MaliciousCodeIsolation = PluginIsolationSupport.NotProvided);
