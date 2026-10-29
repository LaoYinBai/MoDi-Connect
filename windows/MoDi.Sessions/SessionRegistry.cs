using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Sessions;

namespace MoDi.Sessions;

/// <summary>Core-owned two-party topology. It never authenticates a claim, opens a transport or starts business work.</summary>
public sealed class SessionRegistry : ISessionDirectory
{
    private readonly object _gate = new();
    private readonly PeerId _local;
    private readonly Dictionary<SessionId, SessionHandle> _sessions = [];
    private bool _stopping;
    private readonly SessionUpdateHub _updates;
    public ISessionUpdates CreateUpdatesView(PluginInstanceId caller, IResourceScope resources) => _updates.CreateView(caller, resources);
    private void Changed() { if (_updates.HasSubscribers) _updates.Publish(GetSnapshot()); }
    internal static SessionDirectorySnapshot Filter(SessionDirectorySnapshot all, PluginInstanceId caller) => new(
        Array.AsReadOnly(all.Sessions.Where(session => session.OwnerId == caller || session.Businesses.Any(binding => binding.OwnerId == caller))
            .Select(session => session.OwnerId == caller ? session : session with {
                Businesses = Array.AsReadOnly(session.Businesses.Where(binding => binding.OwnerId == caller).ToArray()) }).ToArray()));
    public void RequestStop()
    {
        lock (_gate) { _stopping = true; foreach (var session in _sessions.Values) session.RequestClose(); }
    }
    public void CompleteStop()
    {
        lock (_gate)
        {
            if (!_stopping || _sessions.Values.Any(session => session.SnapshotCore().Connections.Count > 0 || session.SnapshotCore().Businesses.Count > 0))
                throw new InvalidOperationException("Session resource cleanup has not converged");
            foreach (var session in _sessions.Values.ToArray()) session.CompleteClose();
            _updates.Close();
        }
    }
    public SessionRegistry(PeerId local)
    {
        ValidatePeer(local); _local = local; _updates = new(_gate, GetSnapshot);
    }
    public SessionHandle Open(PeerId remote, PluginInstanceId owner)
    {
        ValidatePeer(remote);
        if (remote == _local || owner.Value == Guid.Empty) throw new ArgumentException("Distinct remote and a host owner are required");
        lock (_gate)
        {
            if (_stopping || _sessions.Count >= 128) throw new InvalidOperationException("Stopped registry or active session budget exceeded");
            var id = SessionId.Parse(Guid.NewGuid().ToString("N"));
            var session = new SessionHandle(this, id, _local, remote, owner); _sessions.Add(id, session); Changed(); return session;
        }
    }
    public SessionDirectorySnapshot GetSnapshot()
    { lock (_gate) return new(Array.AsReadOnly(_sessions.Values.Select(session => session.SnapshotCore()).ToArray())); }
    public ISessionDirectory CreateView(PluginInstanceId caller) => new QueryView(this, caller);
    internal bool Owns(SessionHandle session)
    { lock (_gate) return _sessions.TryGetValue(session.GetSnapshot().Id, out var current) && current == session; }
    private sealed class QueryView(SessionRegistry registry, PluginInstanceId caller) : ISessionDirectory
    {
        public SessionDirectorySnapshot GetSnapshot()
        {
            return Filter(registry.GetSnapshot(), caller);
        }
    }
    private static void ValidatePeer(PeerId peer)
    { if (!PeerId.TryParse(peer.Value, out _) || peer.Value.Any(char.IsControl)) throw new ArgumentException("Invalid peer"); }

    // Only core composition obtains this handle; IDs/snapshots alone provide no mutation authority.
    public sealed class SessionHandle
    {
        private readonly SessionRegistry _registry;
        private readonly SessionId _id;
        private readonly PeerId _local, _remote;
        private readonly PluginInstanceId _owner;
        private PeerSessionPhase _phase;
        private readonly Dictionary<ConnectionId, ConnectionBinding> _connections = [];
        private readonly Dictionary<ConnectionId, ExecutionGeneration> _connectionGenerations = [];
        private readonly Dictionary<(BusinessInstanceId, ChannelId), SessionBusinessSnapshot> _businesses = [];
        private readonly Dictionary<BusinessInstanceId, (PluginInstanceId Owner, ExecutionGeneration Generation)> _generations = [];
        private PluginFailure? _failure;
        internal SessionHandle(SessionRegistry registry, SessionId id, PeerId local, PeerId remote, PluginInstanceId owner)
        { _registry = registry; _id = id; _local = local; _remote = remote; _owner = owner; }
        public PeerSessionSnapshot GetSnapshot() { lock (_registry._gate) return SnapshotCore(); }
        internal PeerSessionSnapshot SnapshotCore() => new(_id, _local, _remote, _owner, _phase,
            Array.AsReadOnly(_connections.Values.Select(binding => binding.Snapshot).ToArray()), Array.AsReadOnly(_businesses.Values.ToArray()), _failure);
        public ConnectionBinding BindConnection(PeerId remote, ConnectionId id, TransportProviderId provider)
        {
            lock (_registry._gate)
            {
                EnsureAccepting();
                if (remote != _remote || id.Value == Guid.Empty || !TransportProviderId.TryParse(provider.Value, out _))
                    throw new InvalidOperationException("Connection belongs to another peer or invalid owner");
                if (_connections.Count >= 32 || _connections.ContainsKey(id) || (_connectionGenerations.Count >= 256 && !_connectionGenerations.ContainsKey(id)))
                    throw new InvalidOperationException("Connection already bound or budget exceeded");
                var generation = _connectionGenerations.TryGetValue(id, out var old) ? old.Next() : ExecutionGeneration.From(1);
                var binding = new ConnectionBinding(this, new(id, provider, generation));
                _connections.Add(id, binding); _connectionGenerations[id] = generation;
                _phase = PeerSessionPhase.TransportBound;
                _registry.Changed();
                return binding;
            }
        }
        public void UnbindConnection(ConnectionBinding binding)
        {
            lock (_registry._gate)
            {
                if (binding.Owner != this) throw new InvalidOperationException("Foreign session binding");
                if (_phase == PeerSessionPhase.Closed) return;
                EnsureCurrent();
                if (!_connections.TryGetValue(binding.Snapshot.Id, out var current)) return;
                if (current != binding) throw new InvalidOperationException("Stale connection binding cannot remove its replacement");
                _connections.Remove(binding.Snapshot.Id);
                if (_phase == PeerSessionPhase.TransportBound && _connections.Count == 0) _phase = PeerSessionPhase.Created;
                _registry.Changed();
            }
        }
        public void AttachBusiness(PluginInstanceId owner, BusinessInstanceRequest request, ChannelId channel)
        {
            lock (_registry._gate)
            {
                EnsureAccepting();
                if (owner.Value == Guid.Empty || request.Id.Value == Guid.Empty || request.Generation.Value <= 0 ||
                    request.Scope is not BusinessScope.PeerScope peer || peer.PeerId != _remote || !ChannelId.TryParse(channel.Value, out _))
                    throw new InvalidOperationException("Business scope does not match this two-party session");
                if (_generations.TryGetValue(request.Id, out var old) && (old.Owner != owner || request.Generation.Value < old.Generation.Value ||
                    (request.Generation != old.Generation && _businesses.Keys.Any(key => key.Item1 == request.Id)) ||
                    (request.Generation == old.Generation && !_businesses.Keys.Any(key => key.Item1 == request.Id))))
                    throw new InvalidOperationException("Prior owner/generation still owns this business binding");
                if (_businesses.Count >= 128 || (_generations.Count >= 256 && !_generations.ContainsKey(request.Id))) throw new InvalidOperationException("Business binding budget exceeded");
                if (!_businesses.TryAdd((request.Id, channel), new(owner, request.Id, request.Generation, channel))) throw new InvalidOperationException("Business channel already bound");
                _generations[request.Id] = (owner, request.Generation);
                _registry.Changed();
            }
        }
        public void DetachBusiness(PluginInstanceId owner, BusinessInstanceId id, ExecutionGeneration generation, ChannelId channel)
        {
            lock (_registry._gate)
            {
                EnsureCurrent();
                if (!_businesses.TryGetValue((id, channel), out var binding)) return;
                if (binding.OwnerId != owner || binding.Generation != generation) throw new InvalidOperationException("Stale business release cannot affect a newer binding");
                _businesses.Remove((id, channel));
                _registry.Changed();
            }
        }
        public void RequestClose() { lock (_registry._gate) { if (_phase == PeerSessionPhase.Closed) return; EnsureCurrent(); _phase = PeerSessionPhase.Closing; _registry.Changed(); } }
        public void MarkFailed(PluginFailure failure) { lock (_registry._gate) { EnsureCurrent(); _failure = failure; _phase = PeerSessionPhase.Failed; _registry.Changed(); } }
        public void CompleteClose()
        {
            lock (_registry._gate)
            {
                if (_phase == PeerSessionPhase.Closed) return;
                EnsureCurrent();
                if (_phase != PeerSessionPhase.Closing || _connections.Count != 0 || _businesses.Count != 0)
                    throw new InvalidOperationException("Owned connection/business cleanup has not converged");
                _phase = PeerSessionPhase.Closed; _registry._sessions.Remove(_id);
                _registry.Changed();
            }
        }
        private void EnsureCurrent()
        { if (!_registry._sessions.TryGetValue(_id, out var current) || current != this) throw new InvalidOperationException("Session owner is no longer current"); }
        private void EnsureAccepting()
        { EnsureCurrent(); if (_phase is PeerSessionPhase.Closing or PeerSessionPhase.Closed or PeerSessionPhase.Failed) throw new InvalidOperationException("Session no longer accepts bindings"); }
    }
    public sealed class ConnectionBinding
    {
        internal SessionHandle Owner { get; }
        public SessionConnectionSnapshot Snapshot { get; }
        internal ConnectionBinding(SessionHandle owner, SessionConnectionSnapshot snapshot) { Owner = owner; Snapshot = snapshot; }
    }
}
