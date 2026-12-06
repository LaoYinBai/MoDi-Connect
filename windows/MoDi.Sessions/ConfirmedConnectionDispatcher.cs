using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

/// <summary>Native connection policy. Discovery is not a call to this entry; only a current,
/// caller-owned confirmation may dispatch. Endpoint/claim remain untrusted until the protocol authenticates.</summary>
public sealed partial class ConfirmedConnectionDispatcher(IPeerDirectory peers, TransportRuntime transports, ConnectionLeasePool pool,
    SessionDirectoryPlugin sessions, IProtocolControl protocol, Func<PluginInstanceId, bool> isCurrentCaller,
    Func<PluginInstanceId, MoDi.App.Contracts.Connectivity.PeerId, ProtocolInvitationEndpoint, DateTimeOffset, Guid>? confirmInvitation = null) : IPlugin
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, IChildResourceScope> _pending = [];
    private IResourceScope? _resources; private bool _closing;
    private long _generation;
    public static PluginManifest Declaration => new() { Id = PluginId.Parse("core.connections"), Publisher = "modi.core", Version = "0.1.0",
        ApiRange = "^0.1.13", Roles = [PluginRole.CoreService], PackageDependencies = [new(PluginId.Parse("core.sessions"), "*"), new(PluginId.Parse("core.transports"), "*")] };
    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    { token.ThrowIfCancellationRequested(); _resources = context.Resources; context.Resources.Defer(() => new ValueTask(ReleaseAsync(default))); return Task.CompletedTask; }
    private ConfirmedPeerTarget Require(PluginInstanceId caller, Guid id)
    {
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var target = peers.GetSnapshot().Targets.SingleOrDefault(item => item.ConfirmationId == id && item.OwnerId == caller && item.Availability == TargetAvailability.Available);
        if (target == null) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        return target;
    }
    public Task<ProtocolSessionOwner> ConnectAsync(PluginInstanceId caller, Guid confirmation, CancellationToken token) =>
        ConnectCoreAsync(caller, () => RequireExplicitTarget(caller, confirmation, null), ConnectionIntent.ExplicitTarget, token);
    public Task<ProtocolSessionOwner> ConnectSasAsync(PluginInstanceId caller, Guid confirmation,
        ProtocolAuthorizationMode mode, CancellationToken token) =>
        ConnectCoreAsync(caller, () => RequireExplicitTarget(caller, confirmation, null), ConnectionIntent.ExplicitTarget, token,
            sasMode: mode);
    public Task<ProtocolSessionOwner> ConnectPakeAsync(PluginInstanceId caller, Guid confirmation,
        ReadOnlyMemory<byte> parameters, PakeSecretCode code, ProtocolAuthorizationMode mode, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (parameters.Length is < 46 or > 301 || parameters.Span[..16].IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid PAKE prover parameters", nameof(parameters));
        return ConnectCoreAsync(caller, () => RequireExplicitTarget(caller, confirmation, null), ConnectionIntent.ExplicitTarget, token,
            pakeMode: mode, pakeParameters: parameters, pakeSecret: code);
    }
    public async Task<ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(PluginInstanceId caller, SessionId session,
        Guid confirmation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = RequireExplicitTarget(caller, confirmation, null);
        var owner = sessions.FindAuthenticatedSession(session);
        var sessionPeer = owner.GetSnapshot().Binding.ExpectedPeer;
        if (target.ExpectedPeer is { } expected && expected != sessionPeer)
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        IChildResourceScope call;
        lock (_gate)
        {
            if (_closing || _resources == null || _pending.Count >= 128 || _pending.ContainsKey(confirmation))
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
            call = _resources.CreateChild();
            _pending.Add(confirmation, call);
        }
        try
        {
            ProtocolVerifiedPathSnapshot? attached = null;
            Exception? failure = null;
            var work = call.Resources.Run(async owned =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                ITransportConnection? wire = null;
                ConnectionLeasePool.ConnectionOwner? registered = null;
                try
                {
                    if (RequireExplicitTarget(caller, confirmation, null) != target)
                        throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    var attemptGeneration = ExecutionGeneration.From(Interlocked.Increment(ref _generation));
                    wire = await transports.ConnectAsync(target.Provider, new(sessionPeer, target.Endpoint,
                        ConnectionIntent.ExplicitTarget, attemptGeneration), linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                    if (RequireExplicitTarget(caller, confirmation, null) != target)
                        throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    registered = pool.Register(sessionPeer, wire);
                    wire = null;
                    attached = await owner.AttachPathAsync(registered, linked.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure = error;
                    if (registered != null) await registered.RevokeAsync(new(PluginFailureCode.Unavailable, "Candidate path attach failed"), default).ConfigureAwait(false);
                    else if (wire != null) await wire.CloseAsync(default).ConfigureAwait(false);
                }
            });
            await work.Completion.ConfigureAwait(false);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return attached ?? throw new InvalidOperationException("Missing verified path snapshot");
        }
        finally
        {
            await call.DisposeAsync().ConfigureAwait(false);
            lock (_gate) _pending.Remove(confirmation);
        }
    }
    public async Task<ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(PluginInstanceId caller, SessionId session,
        TransportProviderId provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var owner = sessions.FindAuthenticatedSession(session);
        var sessionPeer = owner.GetSnapshot().Binding.ExpectedPeer;
        var id = Guid.NewGuid();
        IChildResourceScope call;
        lock (_gate)
        {
            if (_closing || _resources == null || _pending.Count >= 128)
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
            call = _resources.CreateChild();
            _pending.Add(id, call);
        }
        try
        {
            ProtocolVerifiedPathSnapshot? attached = null;
            Exception? failure = null;
            var work = call.Resources.Run(async owned =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                await foreach (var wire in transports.AcceptAsync(provider, linked.Token).WithCancellation(linked.Token).ConfigureAwait(false))
                {
                    ConnectionLeasePool.ConnectionOwner? registered = null;
                    try
                    {
                        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                        registered = pool.Register(sessionPeer, wire);
                        attached = await owner.AttachPathAsync(registered, linked.Token).ConfigureAwait(false);
                        return;
                    }
                    catch (Exception error)
                    {
                        failure = error;
                        if (registered != null) await registered.RevokeAsync(new(PluginFailureCode.Unavailable, "Incoming candidate path attach failed"), default).ConfigureAwait(false);
                        else await wire.CloseAsync(default).ConfigureAwait(false);
                        return;
                    }
                }
                failure = new EndOfStreamException("Transport listener ended before accepting a candidate path");
            });
            await work.Completion.ConfigureAwait(false);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return attached ?? throw new InvalidOperationException("Missing accepted verified path snapshot");
        }
        finally
        {
            await call.DisposeAsync().ConfigureAwait(false);
            lock (_gate) _pending.Remove(id);
        }
    }
    public Task<bool> DetachSessionPathAsync(PluginInstanceId caller, SessionId session, ConnectionId connectionId,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var owner = sessions.FindAuthenticatedSession(session);
        return owner.DetachPathAsync(connectionId, token);
    }
    private async Task<ProtocolSessionOwner> ConnectCoreAsync(PluginInstanceId caller, Func<ConfirmedPeerTarget> authorize, ConnectionIntent intent, CancellationToken token,
        string? invitationPresentation = null,
        ProtocolAuthorizationMode? sasMode = null,
        ProtocolAuthorizationMode? pakeMode = null,
        ReadOnlyMemory<byte> pakeParameters = default,
        PakeSecretCode? pakeSecret = null)
    {
        token.ThrowIfCancellationRequested(); var target = authorize(); var confirmation = target.ConfirmationId;
        var status = protocol.GetSnapshot();
        bool qr = invitationPresentation is not null;
        bool Supports(string id) => status.SupportedFeatures.Any(item =>
            item.CapabilityId.Value == id && item.ContractVersion == "0.1.0");
        if (status.Failure != null || !(Supports("protocol.sessions") || qr && Supports("protocol.qr-admission")))
            throw new ProtocolCapabilityUnavailableException(status.Failure?.Diagnostic ?? "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION");
        bool needsAdmission = Supports("protocol.admission") || intent != ConnectionIntent.TrustedReconnect || target.ExpectedPeer == null;
        if (needsAdmission) sessions.RequireAdmission(qr);
        IChildResourceScope call;
        lock (_gate)
        {
            if (_closing || _resources == null || _pending.Count >= 128 || _pending.ContainsKey(confirmation)) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            call = _resources.CreateChild(); _pending.Add(confirmation, call);
        }
        ProtocolSessionOwner? result = null; Exception? failure = null;
        try
        {
            var work = call.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                ITransportConnection? wire = null; ConnectionLeasePool.ConnectionOwner? registered = null; ProtocolSessionOwner? opened = null;
                try
                {
                    if (authorize() != target) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    var attemptGeneration = ExecutionGeneration.From(Interlocked.Increment(ref _generation));
                    wire = await transports.ConnectAsync(target.Provider, new(target.ExpectedPeer, target.Endpoint,
                        intent, attemptGeneration), linked.Token).ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                    if (authorize() != target) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    if (!needsAdmission && target.ExpectedPeer is { } peer) {
                        registered = pool.Register(peer, wire);
                        opened = await sessions.OpenRegisteredConnectionAsync(registered, peer, linked.Token).ConfigureAwait(false);
                    } else {
                        var admissionWire = wire; wire = null; // Admission now owns failed-attempt cleanup.
                        opened = await sessions.AdmitConnectionAsync(admissionWire, target.ExpectedPeer, attemptGeneration, false,
                            linked.Token, invitationPresentation, sasMode, pakeMode, pakeParameters, pakeSecret).ConfigureAwait(false);
                    }
                    linked.Token.ThrowIfCancellationRequested();
                    if (authorize() != target) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
                    linked.Token.ThrowIfCancellationRequested();
                    result = opened;
                }
                catch (Exception error)
                {
                    failure = error;
                    try
                    {
                        if (opened != null) await opened.CloseAsync(default).ConfigureAwait(false);
                        else if (registered != null) await registered.RevokeAsync(new(PluginFailureCode.Unavailable, "Confirmed connection failed"), default).ConfigureAwait(false);
                        else if (wire != null) await wire.CloseAsync(default).ConfigureAwait(false);
                    }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                }
            });
            await work.Completion.ConfigureAwait(false);
            await call.DisposeAsync().ConfigureAwait(false);
            lock (_gate) _pending.Remove(confirmation);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            var transferred = result ?? throw new InvalidOperationException("Missing authenticated result");
            authorize(); RememberConnected(caller, target, transferred); return transferred;
        }
        catch
        {
            if (result != null) await result.CloseAsync(default).ConfigureAwait(false);
            await call.DisposeAsync().ConfigureAwait(false); // Failure retains parent ownership and blocks reuse.
            lock (_gate) _pending.Remove(confirmation);
            throw;
        }
    }
    public async Task ReleaseAsync(CancellationToken token)
    {
        IChildResourceScope[] calls; lock (_gate) { _closing = true; _retained.Clear(); _connected.Clear(); _confirmedInvitations.Clear(); calls = _pending.Values.ToArray(); }
        var cleanup = Task.WhenAll(calls.Select(call => call.DisposeAsync().AsTask()));
        if (token.CanBeCanceled) await cleanup.WaitAsync(token).ConfigureAwait(false); else await cleanup.ConfigureAwait(false);
    }
}
