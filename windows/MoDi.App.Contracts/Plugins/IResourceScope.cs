namespace MoDi.App.Contracts.Plugins;

/// <summary>
/// Host-bound ownership scope. Register background work and own cleanup, never shared provider disposal.
/// No host-wide Stop/registry mutation is exposed. Registration is rejected once this owner stops.
/// Cooperative resource tracking is not a malicious-code sandbox.
/// </summary>
public interface IResourceScope
{
    IOwnedWork Run(Func<CancellationToken, Task> backgroundWork);
    void Defer(Func<ValueTask> cleanup);
}

public interface IOwnedWork
{
    Task Completion { get; }
    /// <summary>Request only; await Completion to observe actual termination.</summary>
    void RequestCancel();
}
