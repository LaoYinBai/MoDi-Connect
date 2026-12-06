using MoDi.App.Contracts.Plugins;

namespace MoDi.Runtime;

public enum ResourceScopeState { Active, Stopping, Stopped, Failed }

/// <summary>Per-owner task/effect cleanup. No global lock or forced termination/hidden restart.</summary>
public sealed partial class OwnedResourceScope : IChildResourceScopeFactory
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<OwnedWork> _work = [];
    private readonly List<Func<ValueTask>> _cleanups = [];
    private readonly HashSet<OwnedResourceScope> _children = [];
    private readonly List<Exception> _workFailures = [];
    private readonly int _maximumEntries;
    private ResourceScopeState _state;
    private Task? _stopTask;
    private Task? _requestStopTask;

    public OwnedResourceScope(int maximumEntries = 256) : this(maximumEntries, 0) { }
    private OwnedResourceScope(int maximumEntries, int depth)
    {
        if (maximumEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        _maximumEntries = maximumEntries;
        _childDepth = depth;
    }
    public ResourceScopeState State { get { lock (_gate) return _state; } }
    public IReadOnlyList<Exception> WorkFailures { get { lock (_gate) return Array.AsReadOnly(_workFailures.ToArray()); } }
    public int PendingCleanupCount { get { lock (_gate) return _cleanups.Count; } }
    internal event Action<Exception>? WorkFaulted;
    internal CancellationToken StoppingToken => _stopping.Token;

    public IOwnedWork Run(Func<CancellationToken, Task> backgroundWork)
    {
        ArgumentNullException.ThrowIfNull(backgroundWork);
        OwnedWork work;
        lock (_gate)
        {
            EnsureActive();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            // Queue, never invoke plugin code synchronously under the registration lock.
            var task = Task.Run(() => backgroundWork(cancellation.Token), cancellation.Token);
            work = new OwnedWork(task, cancellation);
            _work.Add(work);
        }
        work.ObserverRunner = ObserveWorkAsync(work);
        return work;
    }

    private async Task ObserveWorkAsync(OwnedWork work)
    {
        try
        {
            try { await work.Completion.ConfigureAwait(false); }
            catch (OperationCanceledException) when (work.Cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                ReportChildWorkFailure(error);
            }
            work.Observed.TrySetResult();
        }
        catch (Exception error) { work.Observed.TrySetException(error); }
    }
    internal void ReportChildWorkFailure(Exception error)
    {
        var sanitized = SanitizeCrossContextException(error);
        lock (_gate) _workFailures.Add(sanitized);
        WorkFaulted?.Invoke(sanitized);
    }

    internal static Exception SanitizeCrossContextException(Exception error)
    {
        var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(error.GetType().Assembly);
        return context is { IsCollectible: true }
            ? new InvalidOperationException($"{error.GetType().FullName}: {error.Message}")
            : error;
    }

    public void Defer(Func<ValueTask> cleanup)
    {
        _ = TrackCleanup(cleanup);
    }

    // Host-only registration. Completed leases release their slot; plugins cannot erase cleanup obligations.
    internal IDisposable TrackCleanup(Func<ValueTask> cleanup, OwnedResourceScope? child = null)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        Func<ValueTask> slot = () => cleanup();
        lock (_gate) { EnsureActive(); _cleanups.Add(slot); if (child != null) _children.Add(child); }
        return new CleanupRegistration(this, slot, child);
    }

    /// <summary>Cancellation affects this waiter only; cleanup remains owned and observable.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        var invalidation = RequestStopAsync();
        Task stop;
        lock (_gate)
        {
            if (_stopTask == null)
            {
                _state = ResourceScopeState.Stopping;
                var work = _work.ToArray();
                var cleanup = _cleanups.AsEnumerable().Reverse().ToArray();
                _stopTask = Task.Run(() => StopCoreAsync(invalidation, work, cleanup));
            }
            stop = _stopTask;
        }
        return cancellationToken.CanBeCanceled ? stop.WaitAsync(cancellationToken) : stop;
    }

    /// <summary>Revoke new work/cancel owned work first; does not claim effects have been released.</summary>
    public Task RequestStopAsync()
    {
        lock (_gate)
        {
            if (_state == ResourceScopeState.Active) _state = ResourceScopeState.Stopping;
            var children = _children.ToArray();
            return _requestStopTask ??= Task.Run(async () =>
            {
                // Cancel children before joining parent work that may be awaiting one of them.
                var requests = children.Select(child => child.RequestStopAsync()).ToArray();
                try { _stopping.Cancel(); } finally { await Task.WhenAll(requests).ConfigureAwait(false); }
            });
        }
    }

    private async Task StopCoreAsync(Task invalidation, OwnedWork[] work, Func<ValueTask>[] cleanups)
    {
        var errors = new List<Exception>();
        var failedCleanups = new List<Func<ValueTask>>();
        try { await invalidation.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        foreach (var item in work)
        {
            try { await item.Completion.ConfigureAwait(false); }
            catch (OperationCanceledException) when (item.Cancellation.IsCancellationRequested) { }
            catch (Exception) { /* Work failure is reported separately; task termination is still observed. */ }
            try { await item.Observed.Task.ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
            finally { item.Cancellation.Dispose(); }
        }
        foreach (var cleanup in cleanups)
        {
            try { await cleanup().ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); failedCleanups.Add(cleanup); }
        }
        _stopping.Dispose();
        lock (_gate)
        {
            _work.Clear();
            _cleanups.Clear();
            _cleanups.AddRange(failedCleanups.AsEnumerable().Reverse());
            if (errors.Count == 0) _children.Clear();
            _state = errors.Count == 0 ? ResourceScopeState.Stopped : ResourceScopeState.Failed;
        }
        if (errors.Count > 0) throw new AggregateException("Owned cleanup did not complete successfully", errors);
    }

    private void EnsureActive()
    {
        if (_state != ResourceScopeState.Active) throw new ResourceScopeStoppedException();
        if (_work.Count + _cleanups.Count >= _maximumEntries) throw new InvalidOperationException("Owner resource budget exceeded");
    }

    private sealed class OwnedWork(Task completion, CancellationTokenSource cancellation) : IOwnedWork
    {
        public Task Completion => completion;
        internal TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ObserverRunner { get; set; }
        internal CancellationTokenSource Cancellation => cancellation;
        public void RequestCancel()
        {
            if (Completion.IsCompleted) return;
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) when (Completion.IsCompleted) { }
        }
    }
    private sealed class CleanupRegistration(OwnedResourceScope owner, Func<ValueTask> slot, OwnedResourceScope? child) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (owner._state != ResourceScopeState.Active) return;
                owner._cleanups.Remove(slot);
                if (child != null) owner._children.Remove(child);
            }
        }
    }
}
