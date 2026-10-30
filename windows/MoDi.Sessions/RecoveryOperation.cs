using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

public sealed record RecoveryTarget(PeerId Peer, SessionId Session, BusinessInstanceId Business,
    ExecutionGeneration Generation, TransportProviderId Provider);
public enum RecoveryPhase { Created, Preparing, Attempting, Waiting, TransportAvailable, Exhausted, CleanupBlocked, Cancelled, Faulted }
public sealed record RecoverySnapshot(RecoveryPhase Phase, int Attempts, bool NotificationFailed);

/// <summary>One core-owned intent/target/generation, retained across observers. No discovery, wire or business resume.
/// A returned transport candidate still requires approved protocol identity/ready checks and resource-pool registration.</summary>
public sealed class RecoveryOperation
{
    private readonly object _gate = new();
    private readonly RecoveryTarget _target;
    private readonly Func<bool> _valid;
    private readonly Func<CancellationToken, Task<bool>> _cleanup;
    private readonly Func<RecoveryTarget, int, CancellationToken, Task<ITransportConnection?>> _attempt;
    private readonly Action<RecoveryTarget> _notify;
    private readonly TimeSpan _delay;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _running, _stopping;
    private bool _stopRequested, _notificationFailed;
    private int _attempts;
    private RecoveryPhase _phase;
    private ITransportConnection? _candidate;
    public RecoveryTarget Target => _target;
    public RecoverySnapshot Snapshot { get { lock (_gate) return new(_phase, _attempts, _notificationFailed); } }
    public RecoveryOperation(RecoveryTarget target, Func<bool> intentStillValid, Func<CancellationToken, Task<bool>> prepareCleanup,
        Func<RecoveryTarget, int, CancellationToken, Task<ITransportConnection?>> attempt, Action<RecoveryTarget> notifyExhausted, TimeSpan? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(intentStillValid); ArgumentNullException.ThrowIfNull(prepareCleanup);
        ArgumentNullException.ThrowIfNull(attempt); ArgumentNullException.ThrowIfNull(notifyExhausted);
        if (!PeerId.TryParse(target.Peer.Value, out _) || !SessionId.TryParse(target.Session.Value, out _) || target.Business.Value == Guid.Empty ||
            target.Generation.Value <= 0 || !TransportProviderId.TryParse(target.Provider.Value, out _)) throw new ArgumentException("Confirmed immutable recovery scope required");
        _target = target; _valid = intentStillValid; _cleanup = prepareCleanup; _attempt = attempt; _notify = notifyExhausted;
        _delay = retryDelay ?? TimeSpan.FromSeconds(1);
        if (_delay < TimeSpan.Zero || _delay > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(retryDelay));
    }
    public Task RunAsync()
    {
        lock (_gate)
        {
            if (_running != null) return _running;
            if (_stopRequested) return Task.CompletedTask;
            return _running = Task.Run(RunCoreAsync);
        }
    }
    private bool Allowed()
    {
        lock (_gate) if (_stopRequested) return false;
        return _valid(); // Host rechecks its authoritative intent; never call it while holding our state lock.
    }
    private async Task RunCoreAsync()
    {
        var token = _lifetime.Token;
        try
        {
            while (true)
            {
                if (!Allowed()) { CancelState(); return; }
                lock (_gate) { if (_stopRequested) return; _phase = RecoveryPhase.Preparing; }
                if (!await _cleanup(token).ConfigureAwait(false))
                { lock (_gate) if (!_stopRequested) _phase = RecoveryPhase.CleanupBlocked; return; }
                if (!Allowed()) { CancelState(); return; }
                int number;
                lock (_gate) { if (_stopRequested) return; number = ++_attempts; _phase = RecoveryPhase.Attempting; }
                var candidate = await _attempt(_target, number, token).ConfigureAwait(false);
                if (candidate != null)
                {
                    lock (_gate) _candidate = candidate; // Retain ownership even if validation/cleanup fails.
                    if (!Allowed()) { await CloseCandidateAsync().ConfigureAwait(false); CancelState(); return; }
                    if (candidate.Descriptor.Id != _target.Provider || candidate.State != TransportConnectionState.Connected)
                    { await CloseCandidateAsync().ConfigureAwait(false); throw new InvalidDataException("Recovery returned another provider or unavailable stream"); }
                    lock (_gate) { if (!_stopRequested) _phase = RecoveryPhase.TransportAvailable; }
                    return;
                }
                if (!Allowed()) { CancelState(); return; }
                lock (_gate)
                {
                    if (_stopRequested) return;
                    if (_attempts == 5) { _phase = RecoveryPhase.Exhausted; break; }
                    _phase = RecoveryPhase.Waiting;
                }
                await Task.Delay(_delay, token).ConfigureAwait(false);
            }
            try { _notify(_target); }
            catch { lock (_gate) _notificationFailed = true; } // Visible diagnostic; notification failure never creates another attempt.
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { CancelState(); }
        catch { lock (_gate) if (!_stopRequested && _phase != RecoveryPhase.CleanupBlocked) _phase = RecoveryPhase.Faulted; throw; }
    }
    public ITransportConnection? TakeCandidate()
    {
        if (!Allowed()) return null;
        lock (_gate)
        {
            if (_stopRequested || _phase != RecoveryPhase.TransportAvailable) return null;
            var candidate = _candidate; _candidate = null; return candidate;
        }
    }
    private void CancelState() { lock (_gate) _phase = RecoveryPhase.Cancelled; }
    private async Task CloseCandidateAsync()
    {
        ITransportConnection? candidate; lock (_gate) candidate = _candidate;
        if (candidate == null) return;
        try
        {
            await candidate.CloseAsync(default).ConfigureAwait(false);
            if (candidate.State != TransportConnectionState.Closed) throw new IOException("Recovery candidate cleanup incomplete");
            lock (_gate) if (ReferenceEquals(candidate, _candidate)) _candidate = null;
        }
        catch { lock (_gate) _phase = RecoveryPhase.CleanupBlocked; throw; }
    }
    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopping != null) return _stopping;
            _stopRequested = true;
            if (_phase is not RecoveryPhase.Exhausted and not RecoveryPhase.Faulted and not RecoveryPhase.CleanupBlocked) _phase = RecoveryPhase.Cancelled;
            var running = _running;
            return _stopping = Task.Run(async () =>
            {
                try
                {
                    var failures = new List<Exception>();
                    try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                    if (running != null) try { await running.ConfigureAwait(false); } catch (Exception error) { if (Snapshot.Phase != RecoveryPhase.Faulted) failures.Add(error); }
                    try { await CloseCandidateAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
                    if (failures.Count > 0)
                    {
                        lock (_gate) _phase = RecoveryPhase.CleanupBlocked;
                        throw new AggregateException("Recovery cleanup reported failures after joining owned work", failures);
                    }
                }
                finally { _lifetime.Dispose(); }
            });
        }
    }
}
