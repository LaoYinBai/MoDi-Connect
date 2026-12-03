using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

public sealed partial class ConfirmedConnectionDispatcher
{
    private readonly HashSet<TransportProviderId> _listeners = [];
    private readonly Queue<PluginFailure> _listenerFailures = [];
    public IReadOnlyList<PluginFailure> GetListenerFailures() { lock (_gate) return _listenerFailures.ToArray(); }
    /// <summary>Explicit native user/listener authorization, not passive discovery. Ends on caller cancellation;
    /// already transferred Sessions retain their own core-owned lifetime. No Peer guessed from address/name.</summary>
    public async Task ListenAsync(PluginInstanceId caller, TransportProviderId provider,
        Func<ProtocolSessionOwner, CancellationToken, Task> onSession, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(onSession); token.ThrowIfCancellationRequested();
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        sessions.RequireAdmission(qr: true); // Before opening radio/listener or accepting any physical connection.
        var id = Guid.NewGuid(); IChildResourceScope call;
        lock (_gate) {
            if (_closing || _resources == null || _pending.Count >= 128 || !_listeners.Add(provider)) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            try { call = _resources.CreateChild(); _pending.Add(id, call); }
            catch { _listeners.Remove(provider); throw; }
        }
        try {
            var work = call.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                await foreach (var wire in transports.AcceptAsync(provider, linked.Token).WithCancellation(linked.Token).ConfigureAwait(false)) {
                    ProtocolSessionOwner? session = null;
                    bool transferredToAdmission = false;
                    try {
                        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                        var attempt = ExecutionGeneration.From(Interlocked.Increment(ref _generation));
                        transferredToAdmission = true;
                        session = await sessions.AdmitConnectionAsync(wire, null, attempt, true, linked.Token).ConfigureAwait(false);
                        linked.Token.ThrowIfCancellationRequested();
                        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                        await onSession(session, linked.Token).ConfigureAwait(false);
                    } catch (Exception error) {
                        if (session != null) await session.CloseAsync(default).ConfigureAwait(false);
                        else if (!transferredToAdmission) await wire.CloseAsync(default).ConfigureAwait(false);
                        if (error is AggregateException || linked.IsCancellationRequested || !isCurrentCaller(caller)) throw;
                        lock (_gate) {
                            if (_listenerFailures.Count == 32) _listenerFailures.Dequeue();
                            _listenerFailures.Enqueue(new(PluginFailureCode.Unauthorized, "identity-admission:" + error.GetType().Name));
                        }
                    }
                }
            });
            await work.Completion.ConfigureAwait(false);
        } finally {
            await call.DisposeAsync().ConfigureAwait(false);
            lock (_gate) { _pending.Remove(id); _listeners.Remove(provider); }
        }
    }
}
