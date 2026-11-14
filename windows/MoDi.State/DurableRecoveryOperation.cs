namespace MoDi.State;

/// <summary>One retained recovery episode. State must already contain a manually authorized cycle.
/// The restore callback must validate actual Session authentication/readiness, never just a socket.
/// No endpoint, discovery, wire algorithm or UI lifetime is stored here.</summary>
public sealed class DurableRecoveryOperation
{
    private readonly object _gate = new();
    private readonly NextCoreStateStore _state; private readonly string _scope; private readonly Guid _cycle;
    private readonly Func<bool> _authorized;
    private readonly Func<CancellationToken, Task> _cleanup;
    private readonly Func<CancellationToken, Task<bool>> _restore;
    private readonly Action _notify; private readonly TimeSpan _delay;
    private readonly CancellationTokenSource _lifetime = new();
    private Task<bool>? _running; private Task? _stopping; private bool _stopped;
    public RecoveryAttempt? SuccessfulAttempt { get; private set; }
    public bool NotificationFailed { get; private set; }
    public string? LastAttemptFailure { get; private set; }
    public bool IsRunning { get { lock (_gate) return _running is { IsCompleted: false }; } }
    public DurableRecoveryOperation(NextCoreStateStore state, string scope, Func<bool> authorized,
        Func<CancellationToken, Task> cleanup, Func<CancellationToken, Task<bool>> restore, Action notify, TimeSpan? retryDelay = null)
    {
        _state = state; _scope = scope; _authorized = authorized; _cleanup = cleanup; _restore = restore; _notify = notify;
        _delay = retryDelay ?? TimeSpan.FromSeconds(1);
        if (_delay < TimeSpan.Zero || _delay > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(retryDelay));
        _cycle = state.GetSnapshot().Recoveries.Single(item => item.Scope == scope).Cycle;
    }
    public Task<bool> RunAsync() { lock (_gate) return _running ??= _stopped ? Task.FromResult(false) : Task.Run(RunCoreAsync); }
    private async Task<bool> RunCoreAsync()
    {
        var token = _lifetime.Token;
        try {
            while (true) {
                token.ThrowIfCancellationRequested();
                if (!_authorized()) { _state.StopRecovery(_scope, _cycle); return false; }
                try { await _cleanup(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { _state.BlockRecoveryForCleanup(_scope, _cycle); throw; }
                RecoveryAttempt? attempt;
                lock (_gate)
                {
                    if (_stopped || token.IsCancellationRequested) return false;
                    if (!_authorized()) { _state.StopRecovery(_scope, _cycle); return false; }
                    attempt = _state.TryReserveAttempt(_scope, _cycle);
                }
                if (attempt == null) return false;
                bool succeeded;
                try { succeeded = await _restore(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (MoDi.App.Contracts.Plugins.ServiceAccessException error) when (error.Code == MoDi.App.Contracts.Plugins.PluginFailureCode.CleanupIncomplete) { LastAttemptFailure = error.GetType().Name; _state.BlockRecoveryForCleanup(_scope, _cycle); throw; }
                catch (AggregateException error) { LastAttemptFailure = error.GetType().Name; _state.BlockRecoveryForCleanup(_scope, _cycle); throw; }
                catch (Exception error) { LastAttemptFailure = error.GetType().Name; succeeded = false; }
                lock (_gate) {
                    if (_stopped || token.IsCancellationRequested) return false;
                    if (!_authorized()) { _state.StopRecovery(_scope, _cycle); return false; }
                    _state.CompleteAttempt(attempt, succeeded);
                    if (succeeded) { SuccessfulAttempt = attempt; return true; }
                }
                if (_state.TryClaimExhaustedNotification(_scope, _cycle)) {
                    try { _notify(); } catch (Exception error) { NotificationFailed = true; LastAttemptFailure = error.GetType().Name; }
                    return false;
                }
                await Task.Delay(_delay, token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }
    public DurableRecoveryOperation ContinueAfterSuccess()
    {
        lock (_gate) {
            if (_stopped || _running?.IsCompletedSuccessfully != true || SuccessfulAttempt == null || !_authorized()) throw new InvalidOperationException("A live successful episode is required");
            _state.RenewAuthenticatedCycle(SuccessfulAttempt);
            var next = new DurableRecoveryOperation(_state, _scope, _authorized, _cleanup, _restore, _notify, _delay);
            _stopped = true; _stopping = Task.CompletedTask; _lifetime.Dispose(); return next;
        }
    }
    public Task StopAsync()
    {
        lock (_gate) {
            if (_stopping != null) return _stopping;
            Exception? persistenceFailure = null;
            try { _state.StopRecovery(_scope, _cycle); } catch (Exception error) { persistenceFailure = error; }
            finally { _stopped = true; _lifetime.Cancel(); }
            return _stopping = Task.Run(async () => {
                var failures = new List<Exception>(); if (persistenceFailure != null) failures.Add(persistenceFailure);
                if (_running != null) try { await _running.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                try { await _cleanup(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); try { _state.BlockRecoveryForCleanup(_scope, _cycle); } catch (Exception write) { failures.Add(write); } }
                _lifetime.Dispose();
                if (failures.Count > 0) throw new AggregateException("Recovery cleanup did not converge", failures);
            });
        }
    }
}
