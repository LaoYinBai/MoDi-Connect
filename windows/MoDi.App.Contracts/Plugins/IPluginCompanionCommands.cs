using MoDi.App.Contracts.Protocols;

namespace MoDi.App.Contracts.Plugins;

public enum PluginCompanionPhase
{ AwaitingConsent, Reviewing, AwaitingConfirmation, Installing, AwaitingCapability, Ready, Declined, Cancelled, Revoked, Expired, Failed }
/// <summary>Read-only management state. Ready means the requested local capability was actually published
/// on a current authenticated binding; it does not grant a business Channel or prove both peers are ready.</summary>
public sealed record PluginCompanionSnapshot(Guid RequestId, ProtocolSessionBinding Binding, PluginId PluginId,
    string Source, PluginCompanionPhase Phase, PluginImportReview? Review = null, string? FailureCode = null);
/// <summary>Selected trusted UI only. A peer request is not consent to fetch or execute code.
/// Installation still requires a second confirmation bound to the exact locally reviewed package.</summary>
public interface IPluginCompanionCommands : IHostControl
{
    Task<IReadOnlyList<PluginCompanionSnapshot>> GetSnapshotsAsync(CancellationToken cancellationToken);
    Task<PluginCompanionSnapshot> RespondAsync(Guid requestId, bool accepted, CancellationToken cancellationToken);
    Task<PluginCompanionSnapshot> ConfirmInstallAsync(Guid requestId, bool accepted, CancellationToken cancellationToken);
    Task<PluginCompanionSnapshot> CancelAsync(Guid requestId, CancellationToken cancellationToken);
}
