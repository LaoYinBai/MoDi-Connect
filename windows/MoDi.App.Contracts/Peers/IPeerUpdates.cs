using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Peers;

public enum PeerSubscriptionState { None, Active, Stopped, Failed }
public sealed record PeerSubscriptionSnapshot(PeerSubscriptionState State, PluginFailure? Failure = null);
public interface IPeerSnapshotObserver { void OnSnapshot(PeerDirectorySnapshot snapshot); }

/// <summary>One latest-state subscription per service lease. Dispose the lease to stop/join delivery.
/// Revisions may coalesce. Callbacks must not synchronously wait for release of their own lease.</summary>
public interface IPeerUpdates
{
    void Subscribe(IPeerSnapshotObserver observer);
    PeerSubscriptionSnapshot GetStatus();
}
