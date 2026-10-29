using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Lan;

/// <summary>LAN-local DNS-SD reachability metadata. No connection/trust side effects or authority over peer records.</summary>
public sealed class LanServiceObservations : ITransportDiscovery
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _maximumServices;
    private Epoch? _current;
    public LanServiceObservations(Func<DateTimeOffset>? clock = null, int maximumServices = 256)
    {
        if (maximumServices is <= 0 or > 1024) throw new ArgumentOutOfRangeException(nameof(maximumServices));
        _clock = clock ?? (() => DateTimeOffset.UtcNow); _maximumServices = maximumServices;
    }
    public Epoch OpenEpoch()
    {
        lock (_gate)
        {
            if (_current is { Closed: false }) throw new InvalidOperationException("Previous discovery epoch still active");
            return _current = new Epoch(this);
        }
    }
    public Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_current is not { Closed: false } current) return Task.FromResult<IReadOnlyList<TransportObservation>>(Array.Empty<TransportObservation>());
            foreach (var pair in current.Slots.ToArray())
            {
                if (pair.Value.Observation == null || pair.Value.Expires > _clock()) continue;
                pair.Value.Observation = null;
                if (pair.Value.Completed) current.Slots.Remove(pair.Key);
            }
            return Task.FromResult<IReadOnlyList<TransportObservation>>(Array.AsReadOnly(current.Slots.Values.Where(slot => slot.Observation != null).Select(slot => slot.Observation!).ToArray()));
        }
    }
    public sealed class Epoch
    {
        private readonly LanServiceObservations _owner;
        internal bool Closed;
        internal readonly Dictionary<string, Lookup> Slots = new(StringComparer.Ordinal);
        internal Epoch(LanServiceObservations owner) => _owner = owner;
        public Lookup BeginLookup(string serviceKey)
        {
            ValidateKey(serviceKey);
            lock (_owner._gate)
            {
                if (Closed || !ReferenceEquals(_owner._current, this)) throw new InvalidOperationException("Discovery epoch stopped");
                if (!Slots.ContainsKey(serviceKey) && Slots.Count >= _owner._maximumServices) throw new InvalidOperationException("Service observation budget exceeded");
                Slots.TryGetValue(serviceKey, out var previous);
                var lookup = new Lookup(this, serviceKey) { Observation = previous?.Observation, Expires = previous?.Expires ?? default };
                Slots[serviceKey] = lookup; return lookup;
            }
        }
        public void Lost(string serviceKey) { lock (_owner._gate) { if (!Closed && ReferenceEquals(_owner._current, this)) Slots.Remove(serviceKey); } }
        public void Close() { lock (_owner._gate) { if (Closed) return; Closed = true; Slots.Clear(); if (ReferenceEquals(_owner._current, this)) _owner._current = null; } }
        private static void ValidateKey(string key) { if (string.IsNullOrWhiteSpace(key) || key.Length > 512 || key.Any(char.IsControl)) throw new ArgumentException("Invalid opaque service key"); }
        public sealed class Lookup
        {
            private readonly Epoch _epoch;
            private readonly string _key;
            private bool _completed;
            internal bool Completed => _completed;
            internal TransportObservation? Observation;
            internal DateTimeOffset Expires;
            internal Lookup(Epoch epoch, string key) { _epoch = epoch; _key = key; }
            public bool Resolve(TransportEndpoint endpoint, string? displayName, TimeSpan timeToLive)
            {
                lock (_epoch._owner._gate)
                {
                    if (_completed || _epoch.Closed || !ReferenceEquals(_epoch._owner._current, _epoch) || !_epoch.Slots.TryGetValue(_key, out var current) || !ReferenceEquals(current, this)) return false;
                    LanEndpoint.Parse(endpoint.Value);
                    if (displayName is { Length: > 128 } || displayName?.Any(char.IsControl) == true || timeToLive <= TimeSpan.Zero || timeToLive > TimeSpan.FromMinutes(10)) throw new ArgumentException("Invalid service metadata");
                    Observation = new(endpoint, displayName); Expires = _epoch._owner._clock() + timeToLive; _completed = true; return true;
                }
            }
            public void Cancel()
            {
                lock (_epoch._owner._gate) { _completed = true; if (Observation == null && _epoch.Slots.TryGetValue(_key, out var current) && ReferenceEquals(current, this)) _epoch.Slots.Remove(_key); }
            }
        }
    }
}
