using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Trust;

public enum TrustSubscriptionState
{
    None,
    Active,
    Stopped,
    Failed
}

public sealed record TrustSubscriptionSnapshot(
    TrustSubscriptionState State,
    PluginFailure? Failure = null);

public interface ITrustSnapshotObserver
{
    void OnSnapshot(TrustDomainViewSnapshot snapshot);
}

/// <summary>One generation/lease-scoped latest-state subscription per service lease (trust.updates 0.1.0).
/// Disposing the service lease cancels and joins delivery without stopping backend sessions or state.</summary>
public interface ITrustUpdates
{
    void Subscribe(ITrustSnapshotObserver observer);
    TrustSubscriptionSnapshot GetStatus();
}
