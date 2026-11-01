using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

/// <summary>Core resource owner. Only registered transports are closed; a usage handle cannot close another usage.
/// No Connect/Pair/discovery/protocol implementation is called here. IDs are correlation, not authorization grants.</summary>
public sealed partial class ConnectionLeasePool(SessionRegistry sessions)
{
    private readonly SessionRegistry _sessions = sessions;
    private readonly object _gate = new();
    private readonly Dictionary<ConnectionId, ConnectionOwner> _owners = [];
    private Task? _shutdown;
    public Task CloseAsync(CancellationToken cancellationToken)
    {
        Task shutdown;
        lock (_gate)
        {
            if (_shutdown == null)
            {
                var owners = _owners.Values.ToArray();
                _shutdown = Task.Run(async () =>
                {
                    var failures = new List<Exception>();
                    var operations = owners.Select(owner => Task.Run(() => owner.RevokeAsync(
                        new(PluginFailureCode.Unavailable, "Connection resource host stopped"), CancellationToken.None))).ToArray();
                    foreach (var operation in operations)
                    {
                        try { await operation.ConfigureAwait(false); }
                        catch (Exception error) { failures.Add(error); }
                    }
                    if (failures.Count > 0) throw new AggregateException("Connection pool cleanup incomplete", failures);
                });
            }
            shutdown = _shutdown;
        }
        return cancellationToken.CanBeCanceled ? shutdown.WaitAsync(cancellationToken) : shutdown;
    }
    public ConnectionOwner Register(PeerId peer, ITransportConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var id = connection.Id; var descriptor = connection.Descriptor;
        if (!PeerId.TryParse(peer.Value, out _) || id.Value == Guid.Empty || descriptor == null || connection.State != TransportConnectionState.Connected)
            throw new InvalidOperationException("Only a live, explicitly obtained transport may be registered");
        lock (_gate)
        {
            if (_shutdown != null || _owners.Count >= 128 || _owners.ContainsKey(id)) throw new InvalidOperationException("Stopped pool, duplicate/unresolved connection or budget exceeded");
            var owner = new ConnectionOwner(this, peer, connection, id, descriptor); _owners.Add(id, owner); return owner;
        }
    }
    public sealed partial class ConnectionOwner
    {
        private readonly ConnectionLeasePool _pool;
        private readonly PeerId _peer;
        private readonly ITransportConnection _wire;
        private readonly ConnectionId _id;
        private readonly TransportProviderDescriptor _descriptor;
        private ConnectionOwnerPhase _phase;
        private readonly HashSet<Usage> _active = [];
        private readonly HashSet<Usage> _pending = [];
        private readonly Dictionary<SessionRegistry.SessionHandle, SessionRegistry.ConnectionBinding> _bindings = [];
        private Task? _close;
        private OpaqueFrameScheduler? _scheduler;
        private Task? _schedulerClose;
        private int _schedulerTotal, _schedulerLaneBudget;
        private PluginFailure? _revocation, _cleanupFailure;
        internal ConnectionOwner(ConnectionLeasePool pool, PeerId peer, ITransportConnection wire, ConnectionId id, TransportProviderDescriptor descriptor)
        { _pool = pool; _peer = peer; _wire = wire; _id = id; _descriptor = descriptor; }
        /// <summary>Core composition only; no Channel/authentication grant. One sender per owned physical connection.</summary>
        public OpaqueFrameScheduler GetOrCreateFrameScheduler(int totalBudgetBytes, int perLaneBudgetBytes)
        {
            lock (_pool._gate)
            {
                if (_pool._shutdown != null || _phase != ConnectionOwnerPhase.Active || _wire.State != TransportConnectionState.Connected || _protocolIssued)
                    throw new InvalidOperationException("Connection resource owner is unavailable");
                if (_scheduler != null)
                {
                    if (_schedulerTotal != totalBudgetBytes || _schedulerLaneBudget != perLaneBudgetBytes) throw new InvalidOperationException("Shared connection scheduler policy conflict");
                    return _scheduler;
                }
                var scheduler = new OpaqueFrameScheduler(_wire, totalBudgetBytes, perLaneBudgetBytes);
                _schedulerTotal = totalBudgetBytes; _schedulerLaneBudget = perLaneBudgetBytes;
                return _scheduler = scheduler;
            }
        }
        public async Task<IConnectionUsageLease> AcquireAsync(IResourceScope resources, SessionRegistry.SessionHandle session,
            PluginInstanceId owner, BusinessInstanceRequest request, CapabilityId purpose)
        {
            ArgumentNullException.ThrowIfNull(resources);
            var use = AcquireCore(session, owner, request, purpose);
            try { resources.Defer(() => new ValueTask(use.ReleaseAsync(CancellationToken.None))); return use; }
            catch (Exception registration)
            {
                try { await use.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(registration, cleanup); }
                throw;
            }
        }
        private IConnectionUsageLease AcquireCore(SessionRegistry.SessionHandle session, PluginInstanceId owner, BusinessInstanceRequest request, CapabilityId purpose)
        {
            lock (_pool._gate)
            {
                var snapshot = session.GetSnapshot();
                if (_pool._shutdown != null || _phase != ConnectionOwnerPhase.Active || _wire.State != TransportConnectionState.Connected || !_pool._sessions.Owns(session) ||
                    !_pool._owners.TryGetValue(_id, out var current) || current != this || snapshot.RemotePeer != _peer ||
                    snapshot.Phase is not PeerSessionPhase.Created and not PeerSessionPhase.TransportBound || owner.Value == Guid.Empty ||
                    request.Id.Value == Guid.Empty || request.Generation.Value <= 0 || request.Scope is not BusinessScope.PeerScope scope || scope.PeerId != _peer ||
                    !CapabilityId.TryParse(purpose.Value, out _)) throw new InvalidOperationException("Unavailable connection or mismatched owner/session scope");
                if (_active.Count >= 256) throw new InvalidOperationException("Connection usage budget exceeded");
                if (!_bindings.ContainsKey(session)) _bindings.Add(session, session.BindConnection(_peer, _id, _descriptor.Id));
                var use = new Usage(this, session, owner, request, purpose); _active.Add(use); return use;
            }
        }
        public Task RevokeAsync(PluginFailure reason, CancellationToken cancellationToken)
        {
            Task close;
            lock (_pool._gate)
            {
                _revocation ??= reason;
                foreach (var use in _active.Concat(_pending).ToArray()) { use.Phase = ConnectionUsePhase.Revoked; use.Failure = _revocation; _pending.Add(use); }
                _active.Clear(); close = BeginClose();
            }
            return cancellationToken.CanBeCanceled ? close.WaitAsync(cancellationToken) : close;
        }
        private Task BeginClose()
        {
            if (_close != null) return _close;
            _phase = ConnectionOwnerPhase.Closing;
            _schedulerClose = _scheduler?.CloseAsync(); // Reject new frames before native close starts.
            return _close = Task.Run(CloseCoreAsync);
        }
        private async Task CloseCoreAsync()
        {
            try
            {
                ProtocolUsage? protocol;
                lock (_pool._gate) { protocol = _protocolUse; if (protocol != null) protocol.Closing = true; }
                if (protocol != null) await protocol.CancelAsync().ConfigureAwait(false);
                await _wire.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                if (protocol != null) await protocol.DrainAsync().ConfigureAwait(false);
                if (_schedulerClose != null) await _schedulerClose.ConfigureAwait(false);
                if (_wire.State != TransportConnectionState.Closed) throw new InvalidOperationException("Transport did not confirm Closed after cleanup");
                lock (_pool._gate)
                {
                    foreach (var pair in _bindings) pair.Key.UnbindConnection(pair.Value);
                    _bindings.Clear(); _phase = ConnectionOwnerPhase.Closed; _protocolUse = null;
                    foreach (var use in _pending) use.Phase = use.Failure == null ? ConnectionUsePhase.Released : ConnectionUsePhase.Revoked;
                    _pending.Clear();
                    if (_pool._owners.TryGetValue(_id, out var current) && current == this) _pool._owners.Remove(_id);
                }
            }
            catch
            {
                lock (_pool._gate)
                {
                    _phase = ConnectionOwnerPhase.CloseFailed;
                    _cleanupFailure = new(PluginFailureCode.CleanupIncomplete, "Transport close did not converge");
                    foreach (var use in _pending) { use.Phase = ConnectionUsePhase.ReleaseFailed; use.CleanupFailure = _cleanupFailure; }
                }
                throw;
            }
        }
        private Task<ConnectionUseSnapshot> Release(Usage use)
        {
            lock (_pool._gate)
            {
                if (use.Release != null) return use.Release;
                if (use.Phase == ConnectionUsePhase.Active)
                {
                    _active.Remove(use);
                    if (_active.Count > 0 || _protocolUse is { Closing: false })
                    {
                        if (!_active.Any(other => other.Session == use.Session) && _protocolUse?.Session != use.Session &&
                            _bindings.Remove(use.Session, out var binding)) use.Session.UnbindConnection(binding);
                        use.Phase = ConnectionUsePhase.Released;
                        return use.Release = Task.FromResult(Snapshot(use));
                    }
                    use.Phase = ConnectionUsePhase.Releasing; _pending.Add(use); BeginClose();
                }
                return use.Release = CompleteRelease(use);
            }
        }
        private async Task<ConnectionUseSnapshot> CompleteRelease(Usage use)
        {
            if (_close != null) await _close.ConfigureAwait(false);
            lock (_pool._gate) return Snapshot(use);
        }
        private ConnectionUseSnapshot Snapshot(Usage use) => new(_id, use.Session.GetSnapshot().Id, use.Owner, use.Request.Id,
            use.Request.Generation, use.Purpose, use.Phase, _phase, use.Failure, use.CleanupFailure);
        private sealed class Usage(ConnectionOwner connection, SessionRegistry.SessionHandle session, PluginInstanceId owner,
            BusinessInstanceRequest request, CapabilityId purpose) : IConnectionUsageLease
        {
            internal SessionRegistry.SessionHandle Session { get; } = session;
            internal PluginInstanceId Owner { get; } = owner;
            internal BusinessInstanceRequest Request { get; } = request;
            internal CapabilityId Purpose { get; } = purpose;
            internal ConnectionUsePhase Phase;
            internal PluginFailure? Failure;
            internal PluginFailure? CleanupFailure;
            internal Task<ConnectionUseSnapshot>? Release;
            public ConnectionUseSnapshot GetSnapshot() { lock (connection._pool._gate) return connection.Snapshot(this); }
            public Task<ConnectionUseSnapshot> ReleaseAsync(CancellationToken cancellationToken)
            {
                var release = connection.Release(this);
                return cancellationToken.CanBeCanceled ? release.WaitAsync(cancellationToken) : release;
            }
        }
    }
}
