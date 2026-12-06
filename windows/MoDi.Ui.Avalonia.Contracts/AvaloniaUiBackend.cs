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
        MoDi.App.Contracts.Trust.ITrustRecoveryCommands? trustRecovery = null,
        MoDi.App.Contracts.Peers.IPairingAdmissionCommands? pairingAdmission = null)
    {
        PluginImports = pluginImports; PluginCompanions = pluginCompanions; BusinessInstances = businessInstances; Connections = connections;
        TrustDirectory = trustDirectory; TrustRecovery = trustRecovery;
        PairingAdmission = pairingAdmission is null ? null : new BorrowedPairingAdmission(pairingAdmission);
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
    public MoDi.App.Contracts.Peers.IPairingAdmissionCommands? PairingAdmission { get; }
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
    private sealed class BorrowedPairingAdmission(MoDi.App.Contracts.Peers.IPairingAdmissionCommands source)
        : MoDi.App.Contracts.Peers.IPairingAdmissionCommands
    {
        public MoDi.App.Contracts.Peers.PairingAdmissionSnapshot GetSnapshot() => source.GetSnapshot();
        public void SetSelectedMode(MoDi.App.Contracts.Protocols.ProtocolAuthorizationMode mode) => source.SetSelectedMode(mode);
        public Task<MoDi.App.Contracts.Peers.IPeerInvitationLease> CreateInvitationWithModeAsync(
            IReadOnlyList<MoDi.App.Contracts.Plugins.TransportProviderId> providers,
            MoDi.App.Contracts.Protocols.ProtocolAuthorizationMode mode, CancellationToken token) =>
            source.CreateInvitationWithModeAsync(providers, mode, token);
        public Task<MoDi.App.Contracts.Protocols.ProtocolSessionSnapshot> ConnectSasObservationAsync(
            Guid observation, MoDi.App.Contracts.Protocols.ProtocolAuthorizationMode mode, CancellationToken token) =>
            source.ConnectSasObservationAsync(observation, mode, token);
        public Task<bool> ConfirmSasAsync(Guid promptId, CancellationToken token) => source.ConfirmSasAsync(promptId, token);
        public Task<bool> RejectSasAsync(Guid promptId, CancellationToken token) => source.RejectSasAsync(promptId, token);
        public void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, MoDi.App.Contracts.Peers.PakeVerifierSecret verifierRecord) =>
            source.ProvisionPakeVerifier(parameters, verifierRecord);
        public MoDi.App.Contracts.Peers.PakeVerificationWindowSnapshot OpenPakeWindow(
            string registrationId, MoDi.App.Contracts.Protocols.ProtocolAuthorizationMode allowedMode, int durationSeconds, int maxAttempts) =>
            source.OpenPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts);
        public Task<MoDi.App.Contracts.Protocols.ProtocolSessionSnapshot> ConnectPakeObservationAsync(
            Guid observation, ReadOnlyMemory<byte> parameters, MoDi.App.Contracts.Peers.PakeSecretCode code,
            MoDi.App.Contracts.Protocols.ProtocolAuthorizationMode mode, CancellationToken token) =>
            source.ConnectPakeObservationAsync(observation, parameters, code, mode, token);
        public Task<MoDi.App.Contracts.Protocols.ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(
            MoDi.App.Contracts.Connectivity.SessionId session, Guid observation, CancellationToken token) =>
            source.AttachSessionPathAsync(session, observation, token);
        public Task<MoDi.App.Contracts.Protocols.ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(
            MoDi.App.Contracts.Connectivity.SessionId session, MoDi.App.Contracts.Plugins.TransportProviderId provider, CancellationToken token) =>
            source.AcceptSessionPathAsync(session, provider, token);
        public Task<bool> DetachSessionPathAsync(
            MoDi.App.Contracts.Connectivity.SessionId session, MoDi.App.Contracts.Plugins.ConnectionId connectionId, CancellationToken token) =>
            source.DetachSessionPathAsync(session, connectionId, token);
        public Task<bool> DisconnectSessionAsync(
            MoDi.App.Contracts.Connectivity.SessionId session, CancellationToken token = default) =>
            source.DisconnectSessionAsync(session, token);
    }
}
