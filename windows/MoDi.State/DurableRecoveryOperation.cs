namespace MoDi.State;

/// <summary>One retained recovery episode. State must already contain a manually authorized cycle.
/// The restore callback must validate actual Session authentication/readiness, never just a socket.
/// No endpoint, discovery, wire algorithm or UI lifetime is stored here.</summary>
public sealed class DurableRecoveryOperation
{
    private readonly object _gate = new();
    private readonly NextCoreStateStore _state; private readonly string _scope;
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
        if (state.GetSnapshot().Recoveries.Count(item => item.Scope == scope) != 1) throw new InvalidOperationException("An authorized durable cycle is required");
    }
    public Task<bool> RunAsync() { lock (_gate) return _running ??= _stopped ? Task.FromResult(false) : Task.Run(RunCoreAsync); }
    private async Task<bool> RunCoreAsync()
    {
        var token = _lifetime.Token;
        try {
            while (true) {
                token.ThrowIfCancellationRequested();
                if (!_authorized()) { _state.StopRecovery(_scope); return false; }
                try { await _cleanup(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { _state.BlockRecoveryForCleanup(_scope); throw; }
                RecoveryAttempt? attempt;
                lock (_gate) { if (_stopped) return false; attempt = _state.TryReserveAttempt(_scope); }
                if (attempt == null) return false;
                bool succeeded;
                try { succeeded = await _restore(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (AggregateException error) { LastAttemptFailure = error.GetType().Name; _state.BlockRecoveryForCleanup(_scope); throw; }
                catch (Exception error) { LastAttemptFailure = error.GetType().Name; succeeded = false; }
                lock (_gate) {
                    if (_stopped || token.IsCancellationRequested) return false;
                    if (!_authorized()) { _state.StopRecovery(_scope); return false; }
                    _state.CompleteAttempt(attempt, succeeded);
                    if (succeeded) { SuccessfulAttempt = attempt; return true; }
                }
                if (_state.TryClaimExhaustedNotification(_scope)) {
                    try { _notify(); } catch (Exception error) { NotificationFailed = true; LastAttemptFailure = error.GetType().Name; }
                    return false;
                }
                await Task.Delay(_delay, token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }
    public Task StopAsync()
    {
        lock (_gate) {
            if (_stopping != null) return _stopping;
            Exception? persistenceFailure = null;
            try { _state.StopRecovery(_scope); } catch (Exception error) { persistenceFailure = error; }
            finally { _stopped = true; _lifetime.Cancel(); }
            return _stopping = Task.Run(async () => {
                var failures = new List<Exception>(); if (persistenceFailure != null) failures.Add(persistenceFailure);
                if (_running != null) try { await _running.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                try { await _cleanup(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); try { _state.BlockRecoveryForCleanup(_scope); } catch (Exception write) { failures.Add(write); } }
                _lifetime.Dispose();
                if (failures.Count > 0) throw new AggregateException("Recovery cleanup did not converge", failures);
            });
        }
    }
}
