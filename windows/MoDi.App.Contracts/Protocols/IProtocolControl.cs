using MoDi.App.Contracts.Channels;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.App.Contracts.Protocols;

/// <summary>Correlation only, not proof of identity or authority. Evidence must come from an approved binary.</summary>
public sealed record ProtocolSessionBinding(PeerId LocalPeer, PeerId ExpectedPeer, SessionId SessionId,
    ConnectionId ConnectionId, ExecutionGeneration ConnectionGeneration);
public enum ProtocolSessionPhase { Authenticating, Authenticated, Closing, Closed, Revoked, Failed, Recovering }

public sealed record ProtocolVerifiedPathSnapshot(
    int PathAlias,
    ConnectionId ConnectionId,
    TransportProviderId ProviderId,
    ExecutionGeneration ConnectionGeneration);

public sealed record ProtocolSessionSnapshot(ProtocolSessionBinding Binding, ProtocolSessionPhase Phase,
    IReadOnlyList<ProvidedService> PeerCapabilities, PluginFailure? Failure = null)
{
    public IReadOnlyList<ProtocolVerifiedPathSnapshot> ActivePaths { get; init; } = [];

    public ProtocolSessionSnapshot(ProtocolSessionBinding binding, ProtocolSessionPhase phase,
        IReadOnlyList<ProvidedService> peerCapabilities, PluginFailure? failure,
        IReadOnlyList<ProtocolVerifiedPathSnapshot> activePaths)
        : this(binding, phase, peerCapabilities, failure)
    {
        ActivePaths = activePaths ?? [];
    }
}

public sealed record ProtocolAvailability(string ArtifactVersion, string SourceCommit, string VectorSha256,
    IReadOnlyList<ProvidedService> SupportedFeatures, PluginFailure? Failure = null);
public interface IProtocolStatus { ProtocolAvailability GetSnapshot(); }

public enum ProtocolAuthorizationMode { LongTerm, Temporary }

/// <summary>Host-only view of the current admission on this exact Session binding.</summary>
public interface IProtocolAuthorizationStatus : IHostControl
{
    ProtocolAuthorizationMode? GetCurrentAuthorizationMode(ProtocolSessionBinding binding);
    long? GetTemporaryDeadlineMonotonicUs(ProtocolSessionBinding binding) => null;
}

/// <summary>Host-only multi-path control for attaching and revoking verified candidate paths on an authenticated Session.</summary>
public interface IProtocolSessionMultiPathControl : IHostControl
{
    ProtocolSessionBinding Binding { get; }
    Task<ProtocolVerifiedPathSnapshot> AttachPathAsync(IProtocolConnectionUsage usage, CancellationToken cancellationToken);
    Task<bool> DetachPathAsync(ConnectionId connectionId, CancellationToken cancellationToken);
    Task RequestRekeyAsync(CancellationToken cancellationToken);
}

/// <summary>A caller-owned byte usage, not a physical connection. Release must affect only this usage;
/// framing/delivery behavior is described by Descriptor, not guessed from a LAN/P2P enum.</summary>
public interface IProtocolConnectionUsage : IHostControl
{
    PluginInstanceId OwnerId { get; }
    ProtocolSessionBinding Binding { get; }
    TransportProviderDescriptor Descriptor { get; }
    bool IsActive { get; }
    Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
    Task ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>Native control only. Failure retains usage ownership with caller; successful return transfers
/// that usage to this one Session. Discovery/TransportBound and caller-supplied IDs never authenticate it.</summary>
public interface IProtocolControl : IHostControl
{
    ProtocolAvailability GetSnapshot();
    bool IsCurrentAuthenticated(ProtocolSessionBinding binding);
    Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken cancellationToken);
}
public interface IProtocolSessionLease : IHostControl
{
    ProtocolSessionSnapshot GetSnapshot();
    /// <summary>Current binding's validated state/capability changes, ending on close. Not peer-supplied claims.
    /// A consumer cancellation stops only this subscription; it does not close the shared session.</summary>
    IAsyncEnumerable<ProtocolSessionSnapshot> WatchAsync(CancellationToken cancellationToken);
    Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IResourceScope resources, CancellationToken cancellationToken);
    Task<IChannelLease> OpenChannelAsync(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel,
        CapabilityId purpose, ChannelFlowDirection direction, IReadOnlyList<TransportProviderId> allowedProviders,
        IResourceScope resources, CancellationToken cancellationToken = default) =>
        Task.FromException<IChannelLease>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_PROVIDER_POLICY"));
    Task CloseAsync(CancellationToken cancellationToken);
}

public sealed class ProtocolCapabilityUnavailableException(string code) : InvalidOperationException("Protocol capability unavailable: " + code)
{
    public string Code { get; } = code;
}
