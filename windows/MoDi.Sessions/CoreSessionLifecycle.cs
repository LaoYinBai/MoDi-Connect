using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;

/// <summary>Owned by the protected Session plugin. Stores lifecycle ownership, never a parallel authenticated state.
/// Transport creation/target policy remain with their dispatchers; no discovery/Connect/Pair here.</summary>
internal sealed class CoreSessionLifecycle
{
    private readonly object _gate = new();
    private readonly SessionRegistry _sessions;
    private readonly IProtocolControl _protocol;
    private readonly Func<PluginInstanceId> _protocolOwner;
    private readonly Func<ProtocolSessionBinding, CancellationToken, Task> _revoke;
    private readonly IPluginContext _context;
    private readonly Func<ProtocolSessionOwner, IResourceScope, CancellationToken, Task>? _sessionAuthenticated;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly IOwnedWork _reaper;
    private bool _closing;
    private Task? _stop;
    internal CoreSessionLifecycle(SessionRegistry sessions, IProtocolControl protocol, Func<PluginInstanceId> protocolOwner,
        Func<ProtocolSessionBinding, CancellationToken, Task> revoke, IPluginContext context, Func<ProtocolSessionOwner, IResourceScope, CancellationToken, Task>? sessionAuthenticated)
    {
        _sessions = sessions; _protocol = protocol; _protocolOwner = protocolOwner; _revoke = revoke; _context = context; _sessionAuthenticated = sessionAuthenticated;
        if (context.Resources is not IChildResourceScopeFactory) throw new ServiceAccessException(PluginFailureCode.Incompatible);
        _reaper = context.Resources.Run(async token =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                try { await ReapAsync(token).ConfigureAwait(false); }
                catch (AggregateException) { /* Failure remains in its entry/snapshot; never kill other sessions. */ }
        });
    }
    internal async Task<ProtocolSessionOwner> OpenAsync(ConnectionLeasePool.ConnectionOwner connection, PeerId peer, CancellationToken token,
        Func<ProtocolSessionBinding, IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>>? bind = null)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        lock (_gate)
        {
            if (_closing || _entries.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            entry = new(_context.Resources.CreateChild()); _entries.Add(entry.Id, entry);
        }
        try
        {
            var session = await ProtocolSessionOwner.OpenAsync(_sessions, connection, peer, _context.InstanceId,
                _protocolOwner(), _protocol, entry.Scope.Resources, _revoke, token, bind).ConfigureAwait(false);
            lock (_gate) entry.Session = session;
            if (_sessionAuthenticated != null) await _sessionAuthenticated(session, entry.Scope.Resources, token).ConfigureAwait(false);
            entry.Opened.TrySetResult();
            token.ThrowIfCancellationRequested();
            lock (_gate) if (!_closing) return session;
            throw new OperationCanceledException("Session host stopped during authentication");
        }
        catch (Exception opening)
        {
            entry.Opened.TrySetResult();
            try { await CloseEntry(entry).ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
    }
    internal ProtocolSessionOwner FindAuthenticated(SessionId id)
    {
        lock (_gate) {
            var entry = _entries.Values.SingleOrDefault(item => item.Session?.GetSnapshot().Binding.SessionId == id && item.Failure == null && item.Opened.Task.IsCompletedSuccessfully);
            if (_closing || entry?.Session?.GetSnapshot().Phase != ProtocolSessionPhase.Authenticated) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            return entry.Session;
        }
    }
    internal Task<bool> CloseIdleAsync(SessionId id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); ProtocolSessionOwner? owner;
        lock (_gate) {
            if (_closing) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            owner = _entries.Values.SingleOrDefault(item => item.Session?.GetSnapshot().Binding.SessionId == id)?.Session;
        }
        return owner?.TryCloseIdleAsync(token) ?? Task.FromResult(true);
    }
    internal async Task<bool> CloseSessionAsync(SessionId id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Entry? entry;
        lock (_gate) {
            if (_closing) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            entry = _entries.Values.SingleOrDefault(item => item.Session?.GetSnapshot().Binding.SessionId == id);
        }
        if (entry == null) return false;
        await CloseEntry(entry).WaitAsync(token).ConfigureAwait(false);
        return true;
    }
    internal IReadOnlyList<ProtocolSessionOwner> GetSessionOwners()
    {
        lock (_gate)
        {
            return Array.AsReadOnly(_entries.Values
                .Where(item => item.Session != null && item.Failure == null && item.Opened.Task.IsCompletedSuccessfully)
                .Select(item => item.Session!)
                .ToArray());
        }
    }
    internal IReadOnlyList<ProtocolSessionSnapshot> GetSnapshots()
    {
        Entry[] entries; lock (_gate) entries = _entries.Values.Where(item => item.Session != null).ToArray();
        return Array.AsReadOnly(entries.Select(entry =>
        {
            var snapshot = entry.Session!.GetSnapshot();
            return entry.Failure == null ? snapshot : snapshot with { Phase = ProtocolSessionPhase.Failed, Failure = entry.Failure };
        }).ToArray());
    }
    internal async Task ReapAsync(CancellationToken token)
    {
        Entry[] entries; lock (_gate) entries = _entries.Values.Where(item => item.Session != null && item.Failure == null).ToArray();
        var failures = new List<Exception>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Session!.GetSnapshot().Phase is not (ProtocolSessionPhase.Closed or ProtocolSessionPhase.Failed or ProtocolSessionPhase.Revoked or ProtocolSessionPhase.Closing)) continue;
            try { await CloseEntry(entry).WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }
    private Task CloseEntry(Entry entry)
    {
        lock (_gate) return entry.Close ??= Task.Run(async () =>
        {
            Exception? failure = null;
            try { await entry.Scope.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failure = error; }
            await entry.Opened.Task.ConfigureAwait(false); // Cancel scope FIRST, then join pending admission.
            if (failure != null)
            {
                lock (_gate) entry.Failure = new(PluginFailureCode.CleanupIncomplete, "core-session:" + failure.GetType().Name);
                throw failure;
            }
            lock (_gate) if (_entries.TryGetValue(entry.Id, out var current) && current == entry) _entries.Remove(entry.Id);
        });
    }
    internal Task StopAsync()
    {
        lock (_gate) { _closing = true; return _stop ??= Task.Run(StopCoreAsync); }
    }
    private async Task StopCoreAsync()
    {
        var failures = new List<Exception>();
        _reaper.RequestCancel();
        try { await _reaper.Completion.ConfigureAwait(false); } catch (OperationCanceledException) when (_reaper.Completion.IsCanceled) { }
        catch (Exception error) { failures.Add(error); }
        Entry[] entries; lock (_gate) entries = _entries.Values.ToArray();
        var operations = entries.Select(CloseEntry).ToArray();
        foreach (var operation in operations) try { await operation.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0) throw new AggregateException(failures);
    }
    private sealed class Entry(IChildResourceScope scope)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal IChildResourceScope Scope { get; } = scope;
        internal TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ProtocolSessionOwner? Session;
        internal PluginFailure? Failure;
        internal Task? Close;
    }
}
