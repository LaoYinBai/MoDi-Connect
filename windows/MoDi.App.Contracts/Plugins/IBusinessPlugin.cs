namespace MoDi.App.Contracts.Plugins;

public enum BusinessInstanceState { Created, Starting, Running, Stopping, Stopped, StartFailed, StopFailed, Released }
public enum PluginFailureCode { Unavailable, Incompatible, Unauthorized, Cancelled, DependencyMissing, CleanupIncomplete, InternalFailure }
public sealed record PluginFailure(PluginFailureCode Code, string Diagnostic);
public sealed record BusinessInstanceRequest(BusinessInstanceId Id, BusinessScope Scope, ExecutionGeneration Generation);
public sealed record BusinessInstanceSnapshot(BusinessInstanceId Id, BusinessScope Scope,
    ExecutionGeneration Generation, BusinessInstanceState State, PluginFailure? Failure = null);

/// <summary>Creates independent instances; no communication Session is required for local work.</summary>
public interface IBusinessPlugin
{
    IBusinessInstance CreateInstance(BusinessInstanceRequest request);
}

/// <summary>
/// Host serializes each instance. Start only after prior Stop succeeds; no hidden rollback.
/// Stop is awaitable, idempotent and releases only owned tasks, bindings and usage leases.
/// An exception/cancellation is not Stopped and does not permit replacement Start.
/// </summary>
public interface IBusinessInstance
{
    BusinessInstanceSnapshot Snapshot { get; }
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
