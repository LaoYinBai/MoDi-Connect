using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Sessions;

// Ownership topology only. TransportBound is not successful I/O, authentication, wire Ready or Streaming.
public enum PeerSessionPhase { Created, TransportBound, Closing, Closed, Failed }
public sealed record SessionConnectionSnapshot(ConnectionId Id, TransportProviderId Provider, ExecutionGeneration BindingGeneration);
public sealed record SessionBusinessSnapshot(PluginInstanceId OwnerId, BusinessInstanceId Id, ExecutionGeneration Generation, ChannelId Channel);
public sealed record PeerSessionSnapshot(SessionId Id, PeerId LocalPeer, PeerId RemotePeer, PluginInstanceId OwnerId,
    PeerSessionPhase Phase, IReadOnlyList<SessionConnectionSnapshot> Connections, IReadOnlyList<SessionBusinessSnapshot> Businesses,
    PluginFailure? Failure = null);
public sealed record SessionDirectorySnapshot(IReadOnlyList<PeerSessionSnapshot> Sessions);
public interface ISessionDirectory { SessionDirectorySnapshot GetSnapshot(); }
public enum SessionSubscriptionState { None, Active, Stopped, Failed }
public sealed record SessionSubscriptionSnapshot(SessionSubscriptionState State, PluginFailure? Failure = null);
public interface ISessionSnapshotObserver { void OnSnapshot(SessionDirectorySnapshot snapshot); }
public interface ISessionUpdates
{
    void Subscribe(ISessionSnapshotObserver observer);
    SessionSubscriptionSnapshot GetStatus();
}

public enum ConnectionUsePhase { Active, Releasing, Released, Revoked, ReleaseFailed }
public enum ConnectionOwnerPhase { Active, Closing, Closed, CloseFailed }
public sealed record ConnectionUseSnapshot(ConnectionId ConnectionId, SessionId SessionId, PluginInstanceId OwnerId,
    BusinessInstanceId BusinessId, ExecutionGeneration Generation, CapabilityId Purpose, ConnectionUsePhase Phase,
    ConnectionOwnerPhase ConnectionPhase, PluginFailure? Failure = null, PluginFailure? CleanupFailure = null);
/// <summary>Only this usage can be released. No physical connection, send loop or shared close authority is exposed.</summary>
public interface IConnectionUsageLease
{
    ConnectionUseSnapshot GetSnapshot();
    Task<ConnectionUseSnapshot> ReleaseAsync(CancellationToken cancellationToken);
}
