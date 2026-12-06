using MoDi.App.Contracts;

namespace MoDi.Ui.Avalonia;

/// <summary>Current single-active client presentation profile, not the generic multi-peer SDK.
/// Every service is borrowed. No backend startup, shutdown or mutable host registry is exposed.
/// New business capabilities use IPluginContext.Services rather than adding Runtime branches here.</summary>
public interface IAvaloniaUiBackend
{
    IStateSource<ReceiverSnapshot> Receiver { get; }
    IPairingCommands Pairing { get; }
    IAudioSettingsCommands Audio { get; }
    IStateSource<NetworkStatusSnapshot> Network { get; }
    IAppearanceService Appearance { get; }
    IImageSelectionService Images { get; }
    IStartupService Startup { get; }
    IPersonalizationResetService Personalization { get; }
    ILogExportService Logs { get; }
    IMarkdownContentProvider Content { get; }
    IExternalNavigationService Navigation { get; }
    IClipboardService Clipboard { get; }
    IPluginCatalogService Plugins { get; }
    MoDi.App.Contracts.Peers.IPeerConnectionCommands? Connections => null;
    MoDi.App.Contracts.Peers.IPairingAdmissionCommands? PairingAdmission => null;
    MoDi.App.Contracts.Plugins.IBusinessInstanceCommands? BusinessInstances => null;
    MoDi.App.Contracts.Plugins.IPluginImportCommands? PluginImports => null;
    MoDi.App.Contracts.Plugins.IPluginCompanionCommands? PluginCompanions => null;
    MoDi.App.Contracts.Trust.ITrustDomainDirectory? TrustDirectory => null;
    MoDi.App.Contracts.Trust.ITrustRecoveryCommands? TrustRecovery => null;
    IReadOnlyList<IBuiltInFeature> Features { get; }
    string ProductVersion { get; }
    TimeProvider Clock { get; }
    IOnboardingService? Onboarding { get; }
}
