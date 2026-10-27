using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Peers;

/// <summary>Core-owned facts; mutations are never exposed through the plugin's read-only SDK facade.
/// No discovery call invokes a transport, authenticates a claim, or modifies a connection/session.</summary>
public sealed class PeerDirectory : IPeerDirectory
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly PeerUpdateHub _updates;
    private bool _closed;
    private readonly Dictionary<PeerId, string?> _peers = [];
    private readonly Dictionary<PeerId, PeerTrustState> _trust = [];
    private readonly Dictionary<TransportProviderId, Source> _sources = [];
    private readonly Dictionary<(TransportProviderId, string), Observation> _observations = [];
    private long _revision;
    private readonly Dictionary<Guid, ConfirmedPeerTarget> _targets = [];
    public PeerDirectory(Func<DateTimeOffset>? clock = null) { _clock = clock ?? (() => DateTimeOffset.UtcNow); _updates = new(_gate, GetSnapshot); }

    public Source OpenSource(TransportProviderId provider)
    {
        if (!TransportProviderId.TryParse(provider.Value, out _)) throw new ArgumentException("Invalid provider");
        lock (_gate)
        {
            EnsureOpen();
            if (_sources.Count >= 128 && !_sources.ContainsKey(provider)) throw new InvalidOperationException("Source budget exceeded");
            var generation = _sources.TryGetValue(provider, out var old) ? old.Generation.Next() : ExecutionGeneration.From(1);
            if (old != null) old.Closed = true;
            foreach (var key in _observations.Keys.Where(key => key.Item1 == provider).ToArray()) _observations.Remove(key);
            var source = new Source(this, provider, generation);
            _sources[provider] = source; Changed();
            return source;
        }
    }
    public void RememberPeer(PeerId id, string? alias)
    {
        ValidatePeer(id);
        if (alias is { Length: > 128 } || alias?.Any(char.IsControl) == true) throw new ArgumentException("Invalid alias");
        lock (_gate)
        {
            EnsureOpen();
            if (_peers.Count >= 256 && !_peers.ContainsKey(id)) throw new InvalidOperationException("Peer budget exceeded");
            _peers[id] = alias; _trust[id] = PeerTrustState.Remembered; Changed();
        }
    }
    public void RevokePeer(PeerId id)
    {
        ValidatePeer(id);
        lock (_gate)
        {
            EnsureOpen();
            if (!_peers.ContainsKey(id)) return;
            _trust[id] = PeerTrustState.Revoked; Changed();
        }
    }
    public Guid ConfirmTarget(PluginInstanceId owner, Guid observationId)
    {
        if (owner.Value == Guid.Empty) throw new ArgumentException("A host-bound requester is required");
        lock (_gate)
        {
            EnsureOpen();
            if (_targets.Count >= 1024) throw new InvalidOperationException("Confirmation budget exceeded");
            if (_targets.Values.Count(target => target.OwnerId == owner) >= 32) throw new InvalidOperationException("Requester confirmation budget exceeded");
            var observation = _observations.Values.SingleOrDefault(item => item.Snapshot.Id == observationId && item.Snapshot.ExpiresAt > _clock())
                ?? throw new InvalidOperationException("Candidate is no longer available");
            var value = observation.Snapshot;
            var id = Guid.NewGuid();
            _targets.Add(id, new(id, owner, value.Id, value.Provider, value.Endpoint, value.ClaimedPeer, value.Generation, TargetAvailability.Available));
            Changed(); return id;
        }
    }
    public void ClearTarget(PluginInstanceId owner, Guid id)
    {
        lock (_gate)
        {
            if (!_targets.TryGetValue(id, out var target)) return;
            if (target.OwnerId != owner) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            _targets.Remove(id); Changed();
        }
    }
    public IPeerDirectory CreateView(PluginInstanceId caller)
    {
        if (caller.Value == Guid.Empty) throw new ArgumentException("Invalid query owner");
        return new QueryView(this, caller);
    }
    public void ExpireObservations()
    {
        lock (_gate)
        {
            if (_closed) return;
            var expired = _observations.Where(pair => pair.Value.Snapshot.ExpiresAt <= _clock()).Select(pair => pair.Key).ToArray();
            foreach (var key in expired) _observations.Remove(key);
            if (expired.Length > 0) Changed();
        }
    }
    public PeerDirectorySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            ExpireObservations();
            return SnapshotCore();
        }
    }
    private PeerDirectorySnapshot SnapshotCore()
    {
            var now = _clock();
            var observations = _observations.Values.Select(item => item.Snapshot).Where(item => item.ExpiresAt > now).OrderBy(item => item.Id).ToArray();
            var targets = _targets.Values.Select(target => target with { Availability = observations.Any(item =>
                item.Id == target.ObservationId && item.Generation == target.Generation && item.Endpoint == target.Endpoint &&
                item.ClaimedPeer == target.ExpectedPeer)
                ? TargetAvailability.Available : TargetAvailability.Unavailable }).ToArray();
            return new(_revision, Array.AsReadOnly(_peers.OrderBy(item => item.Key.Value, StringComparer.Ordinal)
                    .Select(item => new KnownPeerSnapshot(item.Key, item.Value, _trust[item.Key])).ToArray()),
                Array.AsReadOnly(observations), Array.AsReadOnly(targets));
    }
    public IPeerUpdates CreateUpdatesView(PluginInstanceId caller, IResourceScope resources)
    {
        if (caller.Value == Guid.Empty) throw new ArgumentException("Invalid subscription owner");
        return _updates.CreateView(caller, resources);
    }
    public IPeerTargetCommands CreateCommandsView(PluginInstanceId caller, IResourceScope resources)
    {
        if (caller.Value == Guid.Empty) throw new ArgumentException("Invalid command owner");
        return new PeerTargetCommandsView(this, caller, resources);
    }
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var source in _sources.Values) source.Closed = true;
            _observations.Clear(); Changed(); _updates.Close();
        }
    }
    private void Changed()
    {
        _revision++;
        if (_updates.HasSubscribers) _updates.Publish(SnapshotCore());
    }
    private void EnsureOpen() => ObjectDisposedException.ThrowIf(_closed, this);
    private sealed class QueryView(PeerDirectory directory, PluginInstanceId caller) : IPeerDirectory
    {
        public PeerDirectorySnapshot GetSnapshot()
        {
            var all = directory.GetSnapshot();
            return all with { Targets = Array.AsReadOnly(all.Targets.Where(target => target.OwnerId == caller).ToArray()) };
        }
    }
    private static void ValidatePeer(PeerId peer)
    {
        if (!PeerId.TryParse(peer.Value, out _) || peer.Value.Any(char.IsControl)) throw new ArgumentException("Invalid peer");
    }
    private void Observe(Source source, string key, long revision, TransportEndpoint endpoint, string? name, PeerId? claim, TimeSpan ttl)
    {
        if (key.Length is 0 or > 128 || key.Any(char.IsControl) || revision <= 0 || ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(10))
            throw new ArgumentException("Invalid observation bounds");
        if (name is { Length: > 128 } || name?.Any(char.IsControl) == true || string.IsNullOrWhiteSpace(endpoint.Value)) throw new ArgumentException("Invalid observation metadata");
        if (claim is { } peer) ValidatePeer(peer);
        lock (_gate)
        {
            EnsureCurrent(source);
            var mapKey = (source.Provider, key);
            if (source.Revisions.TryGetValue(key, out var last) && revision <= last) return;
            if (source.Revisions.Count >= 1024 && !source.Revisions.ContainsKey(key)) throw new InvalidOperationException("Source key budget exceeded");
            _observations.TryGetValue(mapKey, out var old);
            if (_observations.Count >= 1024 && old == null) throw new InvalidOperationException("Observation budget exceeded");
            source.Revisions[key] = revision;
            _observations[mapKey] = new(revision, new(old?.Snapshot.Id ?? Guid.NewGuid(), source.Provider, endpoint,
                name, claim, source.Generation, _clock() + ttl));
            Changed();
        }
    }
    private void Lost(Source source, string key, long revision)
    {
        if (key.Length is 0 or > 128 || key.Any(char.IsControl) || revision <= 0) throw new ArgumentException("Invalid loss bounds");
        lock (_gate)
        {
            EnsureCurrent(source);
            if (source.Revisions.TryGetValue(key, out var last) && revision <= last) return;
            if (source.Revisions.Count >= 1024 && !source.Revisions.ContainsKey(key)) throw new InvalidOperationException("Source key budget exceeded");
            source.Revisions[key] = revision;
            if (_observations.Remove((source.Provider, key))) Changed();
        }
    }
    private void Close(Source source)
    {
        lock (_gate)
        {
            if (source.Closed) return;
            source.Closed = true;
            foreach (var key in _observations.Keys.Where(key => key.Item1 == source.Provider).ToArray()) _observations.Remove(key);
            // Keep source generation so reopen never reuses an old token.
            Changed();
        }
    }
    private void EnsureCurrent(Source source)
    {
        if (source.Closed || !_sources.TryGetValue(source.Provider, out var current) || current != source)
            throw new ObjectDisposedException("Discovery source generation");
    }
    private sealed record Observation(long Revision, PeerObservationSnapshot Snapshot);
    public sealed class Source : IDisposable
    {
        private readonly PeerDirectory _directory;
        internal Source(PeerDirectory directory, TransportProviderId provider, ExecutionGeneration generation)
        { _directory = directory; Provider = provider; Generation = generation; }
        internal bool Closed;
        internal readonly Dictionary<string, long> Revisions = new(StringComparer.Ordinal);
        internal TransportProviderId Provider { get; }
        internal ExecutionGeneration Generation { get; }
        public void Observe(string key, long revision, TransportEndpoint endpoint, string? name, PeerId? claimedPeer = null, TimeSpan? ttl = null) =>
            _directory.Observe(this, key, revision, endpoint, name, claimedPeer, ttl ?? TimeSpan.FromMinutes(2));
        public void Lost(string key, long revision) => _directory.Lost(this, key, revision);
        public void Dispose() => _directory.Close(this);
    }
}
