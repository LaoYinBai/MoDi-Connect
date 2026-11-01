namespace MoDi.App.Contracts.Plugins;

/// <summary>Public review result, not execution authority. Confirmation uses a host-issued transaction ID.</summary>
public sealed record PluginImportReview(Guid RequestId, string PluginId, string Version, string Publisher,
    string Source, string PackageSha256, PluginSafetySnapshot Safety, IReadOnlyList<string> RequestedPermissions,
    bool RequiresRestart);

/// <summary>Trusted UI/platform control profile, never handed to arbitrary plugins by role claims.
/// Reviewing only stages and statically checks bytes; only explicit confirmation can execute that exact package.</summary>
public interface IPluginImportCommands : IHostControl
{
    Task<PluginImportReview> ReviewLocalPackageAsync(ReadOnlyMemory<byte> packageBytes, CancellationToken cancellationToken);
    Task<PluginImportReview> ReviewSourceAsync(string source, CancellationToken cancellationToken);
    Task<OperationResult> ConfirmInstallAsync(Guid requestId, bool accepted, CancellationToken cancellationToken);
}
