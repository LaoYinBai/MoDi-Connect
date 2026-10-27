using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Peers;

// Remembered is a local user decision, not cryptographic authentication or wire Ready.
public enum PeerTrustState { Remembered, Revoked }
public enum TargetAvailability { Available, Unavailable }
public sealed record KnownPeerSnapshot(PeerId Id, string? Alias, PeerTrustState Trust);
public sealed record PeerObservationSnapshot(Guid Id, TransportProviderId Provider, TransportEndpoint Endpoint,
    string? AdvertisedName, PeerId? ClaimedPeer, ExecutionGeneration Generation, DateTimeOffset ExpiresAt);
public sealed record ConfirmedPeerTarget(Guid ConfirmationId, PluginInstanceId OwnerId, Guid ObservationId, TransportProviderId Provider, TransportEndpoint Endpoint,
    PeerId? ExpectedPeer, ExecutionGeneration Generation, TargetAvailability Availability);
public sealed record PeerDirectorySnapshot(long Revision, IReadOnlyList<KnownPeerSnapshot> Peers,
    IReadOnlyList<PeerObservationSnapshot> Observations, IReadOnlyList<ConfirmedPeerTarget> Targets);

/// <summary>Immutable query only. Observations/claims are not trust or authorization; this surface cannot connect.</summary>
public interface IPeerDirectory { PeerDirectorySnapshot GetSnapshot(); }
