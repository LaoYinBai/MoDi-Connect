using MoDi.App.Contracts.Plugins;

namespace MoDi.Runtime;

/// <summary>
/// One business owner, not a global connection/session state. Authoritative snapshot never reads
/// a plugin's mutable state after creation. Stop revokes new work before awaiting cleanup.
/// </summary>
public sealed class BusinessInstanceController
{
    private readonly object _gate = new();
    private readonly IBusinessPlugin _plugin;
    private readonly Func<BusinessInstanceRequest, IResourceScope, IServiceResolver> _services;
    private BusinessInstanceSnapshot _snapshot;
    private bool _startedBefore, _releaseRequested;
    private Task? _releaseTask;
    private OwnedResourceScope? _resources;
    private IBusinessInstance? _instance;
    private CancellationTokenSource? _startCancellation;
    private Task? _startTask, _stopTask, _instanceStopTask, _cancelStartTask;
    private Task? _faultCleanupObservation;

    public BusinessInstanceController(IBusinessPlugin plugin, BusinessInstanceId id, BusinessScope scope,
        Func<BusinessInstanceRequest, IResourceScope, IServiceResolver> services)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(services);
        if (id.Value == Guid.Empty) throw new ArgumentException("An initialized business ID is required", nameof(id));
        _plugin = plugin; _services = services;
        _snapshot = new(id, scope, ExecutionGeneration.From(1), BusinessInstanceState.Created);
    }
    public BusinessInstanceSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    /// <summary>Start once per generation. Cancellation during startup is explicit Stop.</summary>
    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_releaseRequested) return Task.FromException(new ObjectDisposedException(nameof(BusinessInstanceController)));
            if (_snapshot.State is BusinessInstanceState.Starting or BusinessInstanceState.Running) return _startTask!;
            if (_snapshot.State is not BusinessInstanceState.Created and not BusinessInstanceState.Stopped)
                return Task.FromException(new InvalidOperationException("Prior lifecycle has not stopped successfully"));
            var generation = _startedBefore ? _snapshot.Generation.Next() : _snapshot.Generation;
            _startedBefore = true;
            _snapshot = _snapshot with { Generation = generation, State = BusinessInstanceState.Starting, Failure = null };
            _instance = null; _stopTask = null; _instanceStopTask = null; _cancelStartTask = null;
            _startCancellation = new CancellationTokenSource();
            _resources = new OwnedResourceScope();
            var request = new BusinessInstanceRequest(_snapshot.Id, _snapshot.Scope, generation);
            var resources = _resources;
            var cancellation = _startCancellation;
            resources.WorkFaulted += error => OwnedWorkFailed(request, resources, error);
            return _startTask = Task.Run(() => StartCoreAsync(request, resources, cancellation.Token));
        }
    }

    /// <summary>Caller cancellation ends only its wait, never the retained cleanup task.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Task stop;
        lock (_gate)
        {
            if (_stopTask == null)
            {
                if (_resources == null)
                {
                    _snapshot = _snapshot with { State = BusinessInstanceState.Stopped };
                    _stopTask = Task.CompletedTask;
                }
                else
                {
                    _snapshot = _snapshot with { State = BusinessInstanceState.Stopping };
                    _stopTask = Task.Run(StopCoreAsync);
                }
            }
            stop = _stopTask;
        }
        return cancellationToken.CanBeCanceled ? stop.WaitAsync(cancellationToken) : stop;
    }

    /// <summary>Final native-owner retirement. Revokes future Start before joining Stop; failed cleanup remains retained.</summary>
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        Task release;
        lock (_gate) {
            _releaseRequested = true;
            release = _releaseTask ??= Task.Run(async () => {
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
                lock (_gate) _snapshot = _snapshot with { State = BusinessInstanceState.Released };
            });
        }
        return cancellationToken.CanBeCanceled ? release.WaitAsync(cancellationToken) : release;
    }

    private async Task StartCoreAsync(BusinessInstanceRequest request, OwnedResourceScope resources, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var context = new BusinessContext(request, resources, _services(request, resources));
            var instance = _plugin.CreateInstance(context) ?? throw new InvalidDataException("Plugin returned no instance");
            lock (_gate) _instance = instance;
            var claim = instance.Snapshot;
            if (claim.Id != request.Id || claim.Scope != request.Scope || claim.Generation != request.Generation)
                throw new InvalidDataException("Plugin returned a different business owner");
            token.ThrowIfCancellationRequested();
            await instance.StartAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_snapshot.State != BusinessInstanceState.Starting || _snapshot.Generation != request.Generation)
                    throw new OperationCanceledException(token);
                _snapshot = _snapshot with { State = BusinessInstanceState.Running };
            }
        }
        catch (Exception startError)
        {
            var errors = await CleanupAsync(resources).ConfigureAwait(false);
            lock (_gate)
                if (_snapshot.State != BusinessInstanceState.Stopping)
                    _snapshot = _snapshot with
                    {
                        State = errors.Count == 0 ? BusinessInstanceState.StartFailed : BusinessInstanceState.StopFailed,
                        Failure = new(errors.Count == 0 ? PluginFailureCode.InternalFailure : PluginFailureCode.CleanupIncomplete,
                            startError.GetType().Name),
                    };
            if (errors.Count > 0) throw new AggregateException(new[] { startError }.Concat(errors));
            throw;
        }
    }

    private async Task StopCoreAsync()
    {
        var resources = _resources!;
        var errors = new List<Exception>();
        try { await CancelStartAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { await resources.RequestStopAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { if (_startTask != null) await _startTask.ConfigureAwait(false); }
        catch (Exception) { /* Start failure is observed; its cached cleanup is checked below. */ }
        errors.AddRange(await CleanupAsync(resources).ConfigureAwait(false));
        _startCancellation!.Dispose();
        lock (_gate)
        {
            if (errors.Count == 0)
            {
                _instance = null;
                _resources = null;
            }
            _snapshot = _snapshot with
            {
                State = errors.Count == 0 ? BusinessInstanceState.Stopped : BusinessInstanceState.StopFailed,
                Failure = errors.Count == 0 ? _snapshot.Failure : new(PluginFailureCode.CleanupIncomplete, "Owned cleanup failed"),
            };
        }
        if (errors.Count > 0) throw new AggregateException(errors);
    }

    private Task CancelStartAsync()
    {
        lock (_gate) return _cancelStartTask ??= Task.Run(_startCancellation!.Cancel);
    }

    private void OwnedWorkFailed(BusinessInstanceRequest request, OwnedResourceScope resources, Exception error)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_resources, resources) || _snapshot.Generation != request.Generation ||
                _snapshot.State is not BusinessInstanceState.Starting and not BusinessInstanceState.Running) return;
            _snapshot = _snapshot with { Failure = new(PluginFailureCode.InternalFailure, error.GetType().Name) };
        }
        // StopAsync retains and observes this generation's cleanup; it never starts a replacement.
        var cleanup = StopAsync(CancellationToken.None);
        _faultCleanupObservation = cleanup.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task<List<Exception>> CleanupAsync(OwnedResourceScope resources)
    {
        var errors = new List<Exception>();
        try { await CancelStartAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { await resources.RequestStopAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        Task stop;
        lock (_gate)
            stop = _instanceStopTask ??= _instance == null ? Task.CompletedTask :
                Task.Run(() => _instance.StopAsync(CancellationToken.None));
        try { await stop.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        try { await resources.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        return errors;
    }

    private sealed record BusinessContext(BusinessInstanceRequest Request, IResourceScope Resources, IServiceResolver Services) : IBusinessContext;
}
