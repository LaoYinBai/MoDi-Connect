using System;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.Peers;
using MoDi.Runtime;
using MoDi.State;
using MoDi.Plugin.Hosting;
using System.IO;
using System.Linq;
using MoDi.App.Contracts.Protocols;
using MoDi.Protocol.Adapter;

namespace MoDi.Desktop.Composition;

/// <summary>Trusted product assembly, outside the generic kernel. C01 registers real Peer/Session roots;
/// later takeover slices supply the remaining admitted plugins before production adoption.
/// Open performs profile I/O; native startup must execute/own it before mounting UI, not from a view.</summary>
internal sealed partial class NextCoreProductComposition : IAsyncDisposable
{
    private readonly object _gate = new();
    private Task? _shutdown;
    private Task? _initialization;
    internal NextCoreStateStore State { get; }
    internal PeerDirectory Peers { get; }
    internal PeerDiscoveryPlugin Discovery { get; }
    internal MoDi.Sessions.SessionRegistry Sessions { get; }
    internal MoDi.Sessions.ConnectionLeasePool Connections { get; }
    internal PluginRuntimeHost Host { get; }
    internal PeerId LocalPeer { get; }
    internal IProtocolControl Protocol { get; }
    internal MoDi.Sessions.TransportRuntime Transports { get; }
    internal MoDi.Sessions.ConfirmedConnectionDispatcher ConnectionControl { get; }
    internal MoDi.Sessions.SessionDirectoryPlugin SessionControl { get; }
    internal MoDi.Sessions.BusinessChannelServicesPlugin BusinessChannels { get; }
    internal MoDi.Plugins.Audio.Windows.WindowsAudioServicesPlugin AudioPlatform { get; }
    internal ProductBusinessPlugin AudioClient { get; }
    internal ProductProtocolAdmissionAuthority? AdmissionAuthority { get; }
    internal IBusinessInstanceCommands BusinessInstances { get; }
    internal MoDi.App.Contracts.Peers.IPeerConnectionCommands PeerConnections { get; }
    internal MoDi.App.Contracts.Peers.IPairingAdmissionCommands PairingAdmission { get; }
    internal TrustDomainService Trust { get; }
    internal TrustCorePlugin TrustControl { get; }
    internal MoDi.App.Contracts.Trust.ITrustDomainDirectory TrustDirectory { get; }
    internal MoDi.App.Contracts.Trust.ITrustRecoveryCommands TrustRecovery { get; }
    internal MoDi.Plugins.Audio.Business.AudioReceiverPlugin AudioRoot { get; }
    private readonly ManagedPluginBackend _plugins;
    internal IPluginImportCommands PluginImports => _plugins.Imports;
    internal IPluginCatalogService PluginCatalog => _plugins.Catalog;
    internal IPluginCompanionCommands PluginCompanions => _plugins.Companions;
    internal PluginCompanionCoordinator PluginCompanionControl => _plugins.Companions;
    internal PluginCompanionExchange PluginCompanionExchange => _plugins.CompanionExchange;

    private NextCoreProductComposition(NextCoreStateStore state, string profile, bool nativePlatform = false,
        System.Collections.Generic.IEnumerable<HostPluginDefinition>? productDefinitions = null, ProtectedLocalIdentity? identity = null)
    {
        State = state; LocalPeer = PeerId.Parse(state.GetSnapshot().LocalPeer);
        Peers = new PeerDirectory(memory: new StatePeerMemoryStore(state));
        Sessions = new(LocalPeer); Connections = new(Sessions);
        AdmissionAuthority = identity is null ? null :
            new ProductProtocolAdmissionAuthority(
                state,
                identity,
                Platform.Runtime.WindowsProtocolClock.NowUs,
                () => DateTimeOffset.UtcNow,
                Platform.Storage.WindowsIdentityProtection.Protect,
                Platform.Storage.WindowsIdentityProtection.Unprotect);
        var protocol = AdmissionAuthority is null ? new ApprovedProtocolPlugin() :
            new ApprovedProtocolPlugin(LocalPeer, AdmissionAuthority,
                () => checked((ulong)Platform.Runtime.WindowsProtocolClock.NowUs()),
                transportProviders: () => Transports!.GetProviders());
        Protocol = protocol;
        Transports = new(IsCurrentPlugin);
        SessionControl = new(Sessions, Connections, protocol, CurrentProtocolOwner, RevokeCompanionBindingAsync, AttachCompanionSessionAsync);
        ConnectionControl = new(Peers, Transports, Connections, SessionControl, protocol, IsCurrentPlugin, Peers.ConfirmInvitationTarget);
        Discovery = new(Peers, Transports.GetDiscoveryProviders, Transports.DiscoverAsync);
        BusinessChannels = new(IsCurrentPlugin, AuthorizeBusinessChannel, () => Transports.GetProviders());
        AudioRoot = new();
        AudioPlatform = new();
        AudioClient = new(CurrentHost, BusinessChannels, MoDi.Plugins.Audio.Business.AudioReceiverPlugin.Declaration.Id);
        var businessInstances = new BusinessInstancesPlugin(CurrentHost, SessionControl, BusinessChannels, id => id == MoDi.Plugins.Audio.Business.AudioReceiverPlugin.Declaration.Id);
        BusinessInstances = businessInstances;
        var peerConnections = new PeerConnectionsPlugin(() => this);
        PeerConnections = peerConnections;
        PairingAdmission = peerConnections.CreateBorrowedPairingAdmission();
        Func<byte[], byte[]>? derivePublicKey = null;
        Func<byte[], ReadOnlyMemory<byte>, byte[]>? signWithSeed = null;
        if (ApprovedProtocolPlugin.IsIntegrationBuild)
        {
            var crypto = ApprovedProtocolPlugin.GetIntegrationIdentityCrypto();
            derivePublicKey = crypto.PublicKey;
            signWithSeed = crypto.Sign;
        }
        Trust = new TrustDomainService(
            state,
            () => SessionControl.GetProtocolSessions(),
            () => Sessions.GetSnapshot(),
            () => Peers.GetSnapshot(),
            derivePublicKey,
            signWithSeed);
        TrustControl = new TrustCorePlugin(Trust);
        TrustDirectory = Trust.CreateDirectoryView();
        TrustRecovery = Trust.CreateBorrowedRecoveryCommands();
        var definitions = new System.Collections.Generic.List<HostPluginDefinition> {
            new(BusinessInstancesPlugin.Declaration, () => businessInstances),
            new(PeerConnectionsPlugin.Declaration, () => peerConnections),
            new(TrustCorePlugin.Declaration, () => TrustControl),
            new(MoDi.Sessions.BusinessChannelServicesPlugin.Declaration, () => BusinessChannels),
            new(ProductBusinessPlugin.Declaration(MoDi.Plugins.Audio.Business.AudioReceiverPlugin.Declaration.Id), () => AudioClient),
            new(MoDi.Plugins.Audio.Windows.WindowsAudioServicesPlugin.Declaration, () => AudioPlatform),
            new(MoDi.Plugins.Audio.Business.AudioReceiverPlugin.Declaration, () => AudioRoot),
            new(PeerDiscoveryPlugin.Declaration, () => Discovery),
            new(MoDi.Sessions.ConfirmedConnectionDispatcher.Declaration, () => ConnectionControl),
            new(MoDi.Sessions.TransportRuntime.Declaration, () => Transports),
            new(PeerDirectoryPlugin.Declaration, () => new PeerDirectoryPlugin(Peers)),
            new(ApprovedProtocolPlugin.Declaration, () => protocol),
            new(MoDi.Sessions.SessionDirectoryPlugin.Declaration, () => SessionControl),
            new(PluginDataPlugin.Declaration, () => new PluginDataPlugin(id => OwnedDataPath(id, profile))),
        };
        if (nativePlatform) definitions.AddRange(CreatePlatformTransportDefinitions(profile));
        if (productDefinitions != null) definitions.AddRange(productDefinitions);
        Host = new PluginRuntimeHost(definitions);
        _plugins = new ManagedPluginBackend(profile, Host, Protocol, Transports);
    }
    private bool AuthorizeBusinessChannel(PluginInstanceId owner, CapabilityId purpose, ProtocolSessionSnapshot session)
    {
        var identity = Host.Snapshots.SingleOrDefault(item => item.InstanceId == owner && item.State == PluginRuntimeState.Initialized);
        var manifest = identity == null ? null : Host.Declarations.SingleOrDefault(item => item.Id == identity.Id);
        return manifest != null && manifest.ProvidedCapabilities.Contains(purpose) && manifest.RemoteRequirements.All(requirement =>
            session.PeerCapabilities.Count(item => item.CapabilityId == requirement.CapabilityId && PluginVersionRange.Matches(requirement.ContractRange, item.ContractVersion)) == 1);
    }
    private PluginRuntimeHost CurrentHost() => Host;
    private bool IsCurrentPlugin(PluginInstanceId instance) => Host.IsCurrentPlugin(instance);
    private PluginInstanceId CurrentProtocolOwner() => Host.Snapshots.Single(entry => entry.Id.Value == "core.protocol" && entry.State == PluginRuntimeState.Initialized).InstanceId;
    private async Task AttachCompanionSessionAsync(MoDi.Sessions.ProtocolSessionOwner session, IResourceScope resources, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await session.PublishLocalCapabilitiesAsync(Host.GetPublishedCapabilities, resources, token).ConfigureAwait(false);
        if (session.GetCompanionSession() is { } profile) await _plugins.CompanionExchange.AttachAsync(session.GetSnapshot().Binding, profile, resources).ConfigureAwait(false);
    }
    private async Task RevokeCompanionBindingAsync(ProtocolSessionBinding binding, CancellationToken token)
    {
        await _plugins.CompanionExchange.CloseRouteAsync(binding).ConfigureAwait(false);
        await _plugins.Companions.RevokeBindingAsync(binding, token).ConfigureAwait(false);
    }
    private string OwnedDataPath(PluginId id, string profile) => Host.Snapshots.Any(entry => entry.Id == id && entry.Protected)
        ? Path.Combine(profile, "nextcore2", "builtin-data", id.Value) : _plugins.Inventory.DataPath(id);
    internal static NextCoreProductComposition Open(string ownedProfileRoot, System.Collections.Generic.IEnumerable<HostPluginDefinition>? productDefinitions = null)
    {
        var state = NextCoreStateStore.Open(ownedProfileRoot);
        try { return new(state, ownedProfileRoot, productDefinitions: productDefinitions); } catch { state.Dispose(); throw; }
    }
    internal Task InitializeAsync(CancellationToken token)
    {
        Task operation;
        lock (_gate)
        {
            if (_shutdown != null) throw new InvalidOperationException("Product is closing");
            operation = _initialization ??= Task.Run(() => _plugins.RestoreAndInitializeAsync(Host));
        }
        return token.CanBeCanceled ? operation.WaitAsync(token) : operation;
    }
    internal Task ShutdownAsync(CancellationToken token)
    {
        Task cleanup; lock (_gate) cleanup = _shutdown ??= ShutdownCoreAsync();
        return token.CanBeCanceled ? cleanup.WaitAsync(token) : cleanup;
    }
    private async Task ShutdownCoreAsync()
    {
        // Start host cancellation before joining bootstrap. A plugin may be waiting for
        // its initialization token; joining first prevents that token from ever cancelling.
        var stoppingHost = Host.ShutdownAsync(CancellationToken.None);
        await _plugins.DisposeAsync().ConfigureAwait(false);
        if (_initialization != null) try { await _initialization.ConfigureAwait(false); } catch { /* Host retains bootstrap failures. */ }
        await stoppingHost.ConfigureAwait(false);
        // A failed plugin stop retains the writer lock: another owner must not reuse uncertain resources.
        State.Dispose();
    }
    public ValueTask DisposeAsync() => new(ShutdownAsync(CancellationToken.None));
}
