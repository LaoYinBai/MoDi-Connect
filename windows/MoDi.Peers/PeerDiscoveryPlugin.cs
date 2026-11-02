using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.Peers;

/// <summary>Passive provider observations -> authoritative Peer directory. No connection, pairing or trust grant.
/// Each source owns a child worker so a slow provider cannot block another provider's discovery.</summary>
public sealed class PeerDiscoveryPlugin(PeerDirectory directory, Func<IReadOnlyList<TransportProviderDescriptor>> providers,
    Func<TransportProviderId, CancellationToken, Task<IReadOnlyList<TransportObservation>>> discover, TimeSpan? interval = null) : IPlugin
{
    private readonly object _gate = new(); private readonly Dictionary<TransportProviderId, Entry> _sources = [];
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(2); private bool _closing; private IOwnedWork? _watcher;
    public static PluginManifest Declaration => new() { Id = PluginId.Parse("core.discovery"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.14", Roles = [PluginRole.CoreService],
        PackageDependencies = [new(PluginId.Parse("core.peers"), "*"), new(PluginId.Parse("core.transports"), "*")] };
    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); if (_interval <= TimeSpan.Zero || _interval > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(interval));
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        _watcher = context.Resources.Run(async owned => {
            while (true)
            {
                owned.ThrowIfCancellationRequested(); var current = providers().Take(129).Select(item => item.Id).ToHashSet();
                if (current.Count > 128) throw new InvalidDataException("Discovery provider budget exceeded");
                Entry[] removed; lock (_gate) removed = _sources.Where(pair => !current.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
                foreach (var entry in removed) await StopSource(entry).ConfigureAwait(false);
                foreach (var id in current)
                {
                    lock (_gate)
                    {
                        if (_closing || _sources.ContainsKey(id)) continue;
                        var source = directory.OpenSource(id);
                        try
                        {
                            owned.ThrowIfCancellationRequested();
                            var child = context.Resources.CreateChild();
                            var entry = new Entry(id, source, child); _sources.Add(id, entry);
                            child.Resources.Defer(() => { source.Dispose(); return ValueTask.CompletedTask; });
                            child.Resources.Run(token => ObserveAsync(entry, token));
                        }
                        catch (ResourceScopeStoppedException) { source.Dispose(); return; }
                        catch
                        {
                            source.Dispose(); // Close this source even if stop rejected its cleanup registration.
                            owned.ThrowIfCancellationRequested(); // Expected stop admission race is cancellation, not cleanup failure.
                            throw;
                        }
                    }
                }
                await Task.Delay(_interval, owned).ConfigureAwait(false);
            }
        });
        return Task.CompletedTask;
    }
    private async Task ObserveAsync(Entry entry, CancellationToken token)
    {
        var known = new HashSet<string>(); long revision = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var observations = (await discover(entry.Id, token).ConfigureAwait(false)).Take(1025).ToArray();
                if (observations.Length > 1024) throw new InvalidDataException("Observation budget exceeded");
                var next = new HashSet<string>();
                foreach (var value in observations)
                {
                    if (string.IsNullOrWhiteSpace(value.Endpoint.Value)) continue;
                    var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Endpoint.Value)));
                    if (!next.Add(key)) continue;
                    var name = value.DisplayName is { Length: <= 128 } text && !text.Any(char.IsControl) ? text : null;
                    entry.Source.Observe(key, ++revision, value.Endpoint, name); // Reachability only, no inferred PeerId.
                }
                foreach (var key in known.Except(next)) entry.Source.Lost(key, ++revision);
                known = next; lock (_gate) entry.Failure = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { lock (_gate) entry.Failure = error.GetType().Name; } // Keep TTL/other sources; no connection/retry loop is started.
            await Task.Delay(_interval, token).ConfigureAwait(false);
        }
    }
    public IReadOnlyDictionary<TransportProviderId, string> GetFailures()
    { lock (_gate) return _sources.Values.Where(item => item.Failure != null).ToDictionary(item => item.Id, item => item.Failure!); }
    private async Task StopSource(Entry entry)
    {
        await entry.Scope.DisposeAsync().ConfigureAwait(false);
        lock (_gate) if (_sources.TryGetValue(entry.Id, out var current) && current == entry) _sources.Remove(entry.Id);
    }
    public async Task ReleaseAsync(CancellationToken token)
    {
        Entry[] entries; lock (_gate) { _closing = true; entries = _sources.Values.ToArray(); }
        _watcher?.RequestCancel();
        if (_watcher != null) try { await _watcher.Completion.ConfigureAwait(false); } catch (OperationCanceledException) when (_watcher.Completion.IsCanceled) { }
        await Task.WhenAll(entries.Select(StopSource)).ConfigureAwait(false);
    }
    private sealed class Entry(TransportProviderId id, PeerDirectory.Source source, IChildResourceScope scope)
    { internal TransportProviderId Id = id; internal PeerDirectory.Source Source = source; internal IChildResourceScope Scope = scope; internal string? Failure; }
}
