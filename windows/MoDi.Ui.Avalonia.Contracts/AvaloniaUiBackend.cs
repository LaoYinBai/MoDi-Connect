using MoDi.App.Contracts;

namespace MoDi.Ui.Avalonia;

/// <summary>Borrowed façade. Receiver/network/audio/pairing objects are wrapped so casting a normal
/// UI reference to IDisposable cannot close a backend adapter. This is misuse protection, not a sandbox.</summary>
public sealed class AvaloniaUiBackend : IAvaloniaUiBackend
{
    public AvaloniaUiBackend(IStateSource<ReceiverSnapshot> receiver, IPairingCommands pairing, IAudioSettingsCommands audio,
        IStateSource<NetworkStatusSnapshot> network, IAppearanceService appearance, IImageSelectionService images,
        IStartupService startup, IPersonalizationResetService personalization, ILogExportService logs,
        IMarkdownContentProvider content, IExternalNavigationService navigation, IClipboardService clipboard,
        IPluginCatalogService plugins, IReadOnlyList<IBuiltInFeature> features, string productVersion,
        TimeProvider clock, IOnboardingService? onboarding = null,
        MoDi.App.Contracts.Plugins.IPluginImportCommands? pluginImports = null,
        MoDi.App.Contracts.Plugins.IPluginCompanionCommands? pluginCompanions = null,
        MoDi.App.Contracts.Plugins.IBusinessInstanceCommands? businessInstances = null,
        MoDi.App.Contracts.Peers.IPeerConnectionCommands? connections = null,
        MoDi.App.Contracts.Trust.ITrustDomainDirectory? trustDirectory = null,
        MoDi.App.Contracts.Trust.ITrustRecoveryCommands? trustRecovery = null)
    {
        PluginImports = pluginImports; PluginCompanions = pluginCompanions; BusinessInstances = businessInstances; Connections = connections;
        TrustDirectory = trustDirectory; TrustRecovery = trustRecovery;
        Receiver = new BorrowedState<ReceiverSnapshot>(receiver); Pairing = new BorrowedPairing(pairing); Audio = new BorrowedAudio(audio);
        Network = new BorrowedState<NetworkStatusSnapshot>(network);
        Appearance = appearance; Images = images; Startup = startup; Personalization = personalization;
        Logs = logs; Content = content; Navigation = navigation; Clipboard = clipboard; Plugins = plugins;
        Features = Array.AsReadOnly(features.ToArray()); ProductVersion = productVersion; Clock = clock; Onboarding = onboarding;
    }
    public IStateSource<ReceiverSnapshot> Receiver { get; }
    public IPairingCommands Pairing { get; }
    public IAudioSettingsCommands Audio { get; }
    public IStateSource<NetworkStatusSnapshot> Network { get; }
    public IAppearanceService Appearance { get; }
    public IImageSelectionService Images { get; }
    public IStartupService Startup { get; }
    public IPersonalizationResetService Personalization { get; }
    public ILogExportService Logs { get; }
    public IMarkdownContentProvider Content { get; }
    public IExternalNavigationService Navigation { get; }
    public IClipboardService Clipboard { get; }
    public IPluginCatalogService Plugins { get; }
    public MoDi.App.Contracts.Peers.IPeerConnectionCommands? Connections { get; }
    public MoDi.App.Contracts.Plugins.IBusinessInstanceCommands? BusinessInstances { get; }
    public MoDi.App.Contracts.Plugins.IPluginImportCommands? PluginImports { get; }
    public MoDi.App.Contracts.Plugins.IPluginCompanionCommands? PluginCompanions { get; }
    public MoDi.App.Contracts.Trust.ITrustDomainDirectory? TrustDirectory { get; }
    public MoDi.App.Contracts.Trust.ITrustRecoveryCommands? TrustRecovery { get; }
    public IReadOnlyList<IBuiltInFeature> Features { get; }
    public string ProductVersion { get; }
    public TimeProvider Clock { get; }
    public IOnboardingService? Onboarding { get; }

    private class BorrowedState<T>(IStateSource<T> source) : IStateSource<T> where T : notnull
    {
        public T Snapshot => source.Snapshot;
        public event Action<T>? SnapshotChanged { add => source.SnapshotChanged += value; remove => source.SnapshotChanged -= value; }
    }
    private sealed class BorrowedPairing(IPairingCommands source) : BorrowedState<PairingSnapshot>(source), IPairingCommands
    {
        public Task<OperationResult> RefreshQrAsync(CancellationToken token) => source.RefreshQrAsync(token);
        public Task<OperationResult> ConnectAsync(string id, CancellationToken token) => source.ConnectAsync(id, token);
    }
    private sealed class BorrowedAudio(IAudioSettingsCommands source) : BorrowedState<AudioSettingsSnapshot>(source), IAudioSettingsCommands
    {
        public Task<OperationResult> SetVolumeAsync(double volume, CancellationToken token) => source.SetVolumeAsync(volume, token);
    }
}
