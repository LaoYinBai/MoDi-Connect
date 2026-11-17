using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;

/// <summary>Native owner of one two-party protocol session. The caller must obtain its physical connection
/// through a confirmed target/listener policy; this consumer never discovers, connects, pairs or decodes wire.
/// It creates its own topology handle, so stopping it cannot close another session's topology.</summary>
public sealed partial class ProtocolSessionOwner
{
    private readonly object _gate = new();
    private readonly SessionRegistry.SessionHandle _session;
    private readonly IProtocolControl _protocol;
    private readonly ConnectionLeasePool.ConnectionOwner _connection;
    private readonly Func<ProtocolSessionBinding, CancellationToken, Task> _revokeCompanions;
    private readonly CancellationTokenSource _lifetime = new();
    private IProtocolConnectionUsage? _bytes;
    private IProtocolSessionLease? _lease;
    private Task? _opening, _monitor, _close;
    private bool _closing, _closed;
    private PluginFailure? _failure;
    private ProtocolSessionOwner(SessionRegistry.SessionHandle session, ConnectionLeasePool.ConnectionOwner connection, IProtocolControl protocol,
        Func<ProtocolSessionBinding, CancellationToken, Task> revokeCompanions)
    { _session = session; _connection = connection; _protocol = protocol; _revokeCompanions = revokeCompanions; }

    public static async Task<ProtocolSessionOwner> OpenAsync(SessionRegistry sessions, ConnectionLeasePool.ConnectionOwner connection,
        PeerId remote, PluginInstanceId sessionOwner, PluginInstanceId protocolOwner, IProtocolControl protocol, IResourceScope resources,
        Func<ProtocolSessionBinding, CancellationToken, Task> revokeCompanions, CancellationToken cancellationToken,
        Func<ProtocolSessionBinding, IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>>? bind = null)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(protocol); ArgumentNullException.ThrowIfNull(resources); ArgumentNullException.ThrowIfNull(revokeCompanions);
        cancellationToken.ThrowIfCancellationRequested();
        var owner = new ProtocolSessionOwner(sessions.Open(remote, sessionOwner), connection, protocol, revokeCompanions);
        lock (owner._gate) owner._opening = Task.Run(() => owner.OpenCoreAsync(connection, protocolOwner, resources, cancellationToken, bind));
        try { await owner._opening.ConfigureAwait(false); lock (owner._gate) if (owner._closing) throw new InvalidOperationException("Session was revoked during initialization"); return owner; }
        catch (Exception opening)
        {
            try { await owner.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(opening, cleanup); }
            throw;
        }
    }
    private async Task OpenCoreAsync(ConnectionLeasePool.ConnectionOwner connection, PluginInstanceId protocolOwner,
        IResourceScope resources, CancellationToken caller,
        Func<ProtocolSessionBinding, IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>>? bind)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _lifetime.Token);
        linked.Token.ThrowIfCancellationRequested();
        var bytes = await connection.AcquireProtocolUsageAsync(resources, _session, protocolOwner).ConfigureAwait(false);
        lock (_gate) _bytes = bytes;
        resources.Defer(() => new ValueTask(CloseAsync(CancellationToken.None))); // LIFO before byte release.
        linked.Token.ThrowIfCancellationRequested();
        var lease = await (bind ?? _protocol.OpenSessionAsync)(bytes.Binding, bytes, linked.Token).ConfigureAwait(false);
        lock (_gate) _lease = lease;
        var snapshot = lease.GetSnapshot();
        if (snapshot.Binding != bytes.Binding || snapshot.Phase != ProtocolSessionPhase.Authenticated || !_protocol.IsCurrentAuthenticated(bytes.Binding))
            throw new InvalidOperationException("Protocol did not authenticate the exact owned binding");
        linked.Token.ThrowIfCancellationRequested();
        lock (_gate) _monitor = Task.Run(() => ObserveAsync(lease, bytes.Binding));
    }
    public ProtocolSessionSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            if (_bytes == null) throw new InvalidOperationException("No protocol binding was allocated");
            if (_closed) return new(_bytes.Binding, ProtocolSessionPhase.Closed, [], _failure);
            if (_failure != null) return new(_bytes.Binding, ProtocolSessionPhase.Failed, [], _failure);
            if (_closing) return new(_bytes.Binding, ProtocolSessionPhase.Closing, []);
            var snapshot = _lease?.GetSnapshot();
            if (snapshot == null || snapshot.Binding != _bytes.Binding) return new(_bytes.Binding, ProtocolSessionPhase.Authenticating, []);
            if (snapshot.Phase == ProtocolSessionPhase.Authenticated && (!_bytes.IsActive || !_protocol.IsCurrentAuthenticated(_bytes.Binding)))
                return new(_bytes.Binding, ProtocolSessionPhase.Revoked, [], new(PluginFailureCode.Unauthorized, "Protocol authority revoked"));
            // Detach foreign collections. Only approved binary state/live authority can report Authenticated.
            return snapshot with { PeerCapabilities = Array.AsReadOnly(snapshot.PeerCapabilities.ToArray()) };
        }
    }
    public PeerId? GetLongTermPeer()
    {
        lock (_gate)
        {
            var snapshot = GetSnapshot();
            return snapshot.Phase == ProtocolSessionPhase.Authenticated &&
                _lease is IProtocolAuthorizationStatus authorization &&
                authorization.GetCurrentAuthorizationMode(snapshot.Binding) == ProtocolAuthorizationMode.LongTerm
                    ? snapshot.Binding.ExpectedPeer
                    : null;
        }
    }

    public IProtocolCompanionSession? GetCompanionSession()
    {
        var snapshot = GetSnapshot();
        if (snapshot.Phase != ProtocolSessionPhase.Authenticated || !snapshot.PeerCapabilities.Any(item => item.CapabilityId.Value == "plugin.install-coordination" && item.ContractVersion == "0.1.0")) return null;
        lock (_gate)
        {
            if (_lease is not IProtocolCompanionSession profile) return null;
            if (profile.Binding != snapshot.Binding) throw new InvalidDataException("Companion profile belongs to another Session");
            return profile;
        }
    }
    private async Task ObserveAsync(IProtocolSessionLease lease, ProtocolSessionBinding binding)
    {
        try
        {
            await foreach (var snapshot in lease.WatchAsync(_lifetime.Token).WithCancellation(_lifetime.Token).ConfigureAwait(false))
            {
                if (snapshot.Binding == binding && snapshot.Phase == ProtocolSessionPhase.Recovering && snapshot.Failure is null)
                    continue;
                if (snapshot.Binding != binding || snapshot.Phase != ProtocolSessionPhase.Authenticated || !_protocol.IsCurrentAuthenticated(binding))
                { lock (_gate) _failure = snapshot.Failure; _ = CloseAsync(CancellationToken.None); return; }
            }
            if (!_lifetime.IsCancellationRequested)
            {
                lock (_gate) _failure = new(PluginFailureCode.Unavailable, "Protocol state stream ended");
                _ = CloseAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        { lock (_gate) _failure = new(PluginFailureCode.InternalFailure, "protocol-state:" + error.GetType().Name); _ = CloseAsync(CancellationToken.None); }
        // Never await our own close here: the retained close task joins this observer.
    }
    public Task CloseAsync(CancellationToken cancellationToken,
        Func<ProtocolSessionBinding, IProtocolConnectionUsage, CancellationToken, Task<IProtocolSessionLease>>? bind = null)
    {
        Task operation;
        lock (_gate) { _closing = true; operation = _close ??= Task.Run(CloseCoreAsync); }
        return cancellationToken.CanBeCanceled ? operation.WaitAsync(cancellationToken) : operation;
    }
    private async Task CloseCoreAsync()
    {
        var failures = new List<Exception>();
        try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (_opening != null) try { await _opening.ConfigureAwait(false); } catch { /* Startup failure is separate from cleanup outcome. */ }
        if (_capabilityOpening != null) try { await _capabilityOpening.ConfigureAwait(false); } catch { /* Admission observes initial publication failure; cleanup still joins it. */ }
        if (_capabilityPublication != null) try { await _capabilityPublication.Completion.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception error) { failures.Add(error); }
        if (_monitor != null) try { await _monitor.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (_bytes != null)
            try { await _revokeCompanions(_bytes.Binding, CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        failures.AddRange(await CloseChannelsAsync().ConfigureAwait(false));
        if (_lease != null) try { await _lease.CloseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (_bytes != null) try { await _bytes.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        if (failures.Count > 0)
        {
            var failure = new PluginFailure(PluginFailureCode.CleanupIncomplete, "Protocol session cleanup did not converge");
            lock (_gate) _failure = failure;
            _session.MarkFailed(failure); throw new AggregateException(failures);
        }
        try { _session.RequestClose(); _session.CompleteClose(); }
        catch (Exception error)
        {
            var failure = new PluginFailure(PluginFailureCode.CleanupIncomplete, "Session topology cleanup did not converge");
            lock (_gate) _failure = failure; _session.MarkFailed(failure); throw new AggregateException(error);
        }
        lock (_gate) _closed = true;
    }
}
