using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Transports;

namespace MoDi.Transports.Lan.Windows;

public enum LanDnsSdState { New, Starting, Active, Closing, Closed, ReleaseFailed }

/// <summary>Bounded metadata and retained native cleanup. Never probes, connects or authenticates a peer.</summary>
public sealed class LanDnsSdDiscovery(ILanDnsSdOperations native) : ITransportDiscovery, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly LanServiceObservations _observations = new();
    private readonly Dictionary<string, Resolution> _resolving = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stopResolutions = new();
    private LanServiceObservations.Epoch? _epoch;
    private IAsyncDisposable? _browse;
    private Task? _starting, _closing;
    private Exception? _fault;
    private long _resolutionFailures;
    private LanDnsSdState _state;
    public LanDnsSdState State { get { lock (_gate) return _state; } }
    public long ResolutionFailures => Interlocked.Read(ref _resolutionFailures);
    internal int OwnedResolutionCount { get { lock (_gate) return _resolving.Count; } }
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task start;
        lock (_gate)
        {
            if (_state != LanDnsSdState.New) throw new InvalidOperationException("Discovery cannot be reinitialized");
            _epoch = _observations.OpenEpoch(); _state = LanDnsSdState.Starting;
            start = _starting = Task.Run(() =>
            {
                try
                {
                    var browse = native.Browse(Found, Failed);
                    lock (_gate) { _browse = browse; if (_state == LanDnsSdState.Starting) _state = LanDnsSdState.Active; }
                }
                catch (Exception error) { lock (_gate) { _fault = error; _epoch.Close(); _state = LanDnsSdState.ReleaseFailed; } throw; }
            });
        }
        return WaitStartedAsync(start, cancellationToken);
    }
    private async Task WaitStartedAsync(Task operation, CancellationToken cancellationToken)
    {
        await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate) if (_state != LanDnsSdState.Active) throw new InvalidOperationException("LAN discovery stopped during startup");
    }
    public Task<IReadOnlyList<TransportObservation>> DiscoverAsync(CancellationToken cancellationToken) => _observations.DiscoverAsync(cancellationToken);
    private void Found(LanDnsSdService service)
    {
        if (!ValidName(service.Name)) return;
        var key = service.Name.ToLowerInvariant(); // DNS names are case-insensitive; display text remains original.
        Resolution? operation = null, cancel = null;
        lock (_gate)
        {
            if (_state is not (LanDnsSdState.Starting or LanDnsSdState.Active)) return;
            if (service.TimeToLive <= TimeSpan.Zero)
            {
                _epoch!.Lost(key);
                if (_resolving.TryGetValue(key, out cancel)) { cancel.Invalidated = true; cancel.Next = null; }
            }
            else if (_resolving.TryGetValue(key, out var current))
            {
                if (current.Invalidated) current.Next = service; // replace only after the old native operation terminates
                return;
            }
            else
            {
                if (_resolving.Count >= 16) return;
                LanServiceObservations.Epoch.Lookup lookup;
                try { lookup = _epoch!.BeginLookup(key); } catch (InvalidOperationException) { return; }
                operation = new(lookup, _stopResolutions.Token); _resolving.Add(key, operation);
            }
        }
        cancel?.RequestCancel();
        if (operation == null) return;
        var owned = operation;
        _ = Task.Run(async () =>
        {
            try
            {
                bool active; lock (_gate) active = _state is LanDnsSdState.Starting or LanDnsSdState.Active;
                if (!active) { owned.Lookup.Cancel(); return; }
                var endpoint = await native.ResolveAsync(service.Name, owned.Token).ConfigureAwait(false);
                if (endpoint == null) { owned.Lookup.Cancel(); return; }
                owned.Lookup.Resolve(TransportEndpoint.Parse($"udp://{endpoint.Address}:{endpoint.Port}"),
                    service.Name[..^"._modi._udp.local".Length], service.TimeToLive > TimeSpan.FromMinutes(10) ? TimeSpan.FromMinutes(10) : service.TimeToLive);
            }
            catch (OperationCanceledException) when (owned.Token.IsCancellationRequested) { owned.Lookup.Cancel(); }
            catch (Exception error)
            {
                owned.Lookup.Cancel(); Interlocked.Increment(ref _resolutionFailures);
                System.Diagnostics.Trace.TraceWarning("LAN DNS-SD resolution failed ({0})", error.GetType().Name);
            } // one failed DNS resolution does not fail other candidates; never report it connected
            finally
            {
                owned.Dispose(); LanDnsSdService? next;
                lock (_gate) { _resolving.Remove(key); next = _state is LanDnsSdState.Starting or LanDnsSdState.Active ? owned.Next : null; }
                owned.Finished.TrySetResult();
                if (next != null) Found(next);
            }
        });
    }
    internal static bool ValidName(string? name) => name is { Length: > 17 and <= 145 } &&
        name.EndsWith("._modi._udp.local", StringComparison.OrdinalIgnoreCase) && !name.Any(char.IsControl);
    private void Failed(Exception error) { lock (_gate) _fault ??= error; _ = DisposeAsync(); }
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closing != null) return new(_closing);
            _state = LanDnsSdState.Closing; _epoch?.Close(); var starting = _starting;
            return new(_closing = Task.Run(async () =>
            {
                var errors = new List<Exception>();
                _stopResolutions.Cancel();
                if (starting != null) try { await starting.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                IAsyncDisposable? browse; lock (_gate) browse = _browse;
                if (browse != null) try { await browse.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
                Task[] pending; lock (_gate) pending = _resolving.Values.Select(item => item.Finished.Task).ToArray();
                await Task.WhenAll(pending).ConfigureAwait(false);
                _stopResolutions.Dispose();
                lock (_gate)
                {
                    if (_fault != null && !errors.Contains(_fault)) errors.Add(_fault);
                    _state = errors.Count == 0 ? LanDnsSdState.Closed : LanDnsSdState.ReleaseFailed;
                }
                if (errors.Count != 0) throw new AggregateException("DNS-SD cleanup failed", errors);
            }));
        }
    }
    private sealed class Resolution : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop;
        private bool _disposed;
        internal CancellationToken Token { get; }
        internal readonly LanServiceObservations.Epoch.Lookup Lookup;
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Invalidated;
        internal LanDnsSdService? Next;
        // Retain the token value: querying a disposed source's Token property is not permitted.
        internal Resolution(LanServiceObservations.Epoch.Lookup lookup, CancellationToken stop)
        { _stop = CancellationTokenSource.CreateLinkedTokenSource(stop); Token = _stop.Token; Lookup = lookup; }
        internal void RequestCancel() { lock (_gate) if (!_disposed) _stop.Cancel(); }
        public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _stop.Dispose(); } }
    }
}
