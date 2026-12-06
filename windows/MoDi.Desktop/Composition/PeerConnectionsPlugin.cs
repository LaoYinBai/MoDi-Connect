using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Sessions;

namespace MoDi.Desktop.Composition;

/// <summary>Native selected-UI bridge to the actual generic dispatcher. No Audio/transport enum,
/// protocol codec or mutable registry is exposed through the SDK.</summary>
internal sealed class PeerConnectionsPlugin(Func<NextCoreProductComposition> product)
    : IPlugin, IPeerConnectionCommands, IPairingAdmissionCommands
{
    internal static PluginManifest Declaration => new()
    {
        Id = PluginId.Parse("core.client-connections"),
        Publisher = "modi.core",
        Version = "0.1.0",
        ApiRange = "^0.1.24",
        Roles = [PluginRole.CoreService],
        PackageDependencies = [new(PluginId.Parse("core.connections"), "*"), new(PluginId.Parse("core.peers"), "*")],
    };

    private readonly object _gate = new();
    private readonly HashSet<IChildResourceScope> _calls = [];
    private readonly HashSet<Invitation> _invitations = [];
    private ProtocolAuthorizationMode _fallbackMode = ProtocolAuthorizationMode.LongTerm;
    private IResourceScope? _resources;
    private PluginInstanceId _caller;
    private bool _closing;

    public Task InitializeAsync(IPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _resources = context.Resources;
        _caller = context.InstanceId;
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(default)));
        return Task.CompletedTask;
    }

    internal IPairingAdmissionCommands CreateBorrowedPairingAdmission() => new BorrowedPairingView(this);

    private void Require()
    {
        lock (_gate)
            if (_closing || _resources == null || !product().Host.IsCurrentPlugin(_caller))
                throw new ServiceAccessException(PluginFailureCode.Unavailable);
    }

    public PeerDirectorySnapshot GetPeers() { Require(); return product().Peers.GetSnapshot(); }
    public IReadOnlyList<TransportProviderDescriptor> GetProviders() { Require(); return product().Transports.GetProviders(); }
    public IReadOnlyList<ProtocolSessionSnapshot> GetSessions() { Require(); return product().SessionControl.GetProtocolSessions(); }

    public PairingAdmissionSnapshot GetSnapshot()
    {
        Require();
        var core = product();
        var sessionProjections = core.SessionControl.GetActiveSessionOwners()
            .Select(owner =>
            {
                var snap = owner.GetSnapshot();
                return new SessionAuthorizationProjectionSnapshot(
                    snap.Binding.SessionId,
                    snap.Binding.ExpectedPeer,
                    snap.Phase,
                    owner.GetAuthorizationMode(),
                    owner.GetTemporaryDeadlineMonotonicUs(),
                    snap.ActivePaths);
            })
            .ToArray();
        if (core.AdmissionAuthority is { } authority)
            return authority.CaptureSnapshot(sessionProjections);
        lock (_gate)
            return new PairingAdmissionSnapshot(_fallbackMode, [], [], [], Array.AsReadOnly(sessionProjections));
    }

    public void SetSelectedMode(ProtocolAuthorizationMode mode)
    {
        Require();
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (product().AdmissionAuthority is { } authority) authority.SetSelectedMode(mode);
        else lock (_gate) _fallbackMode = mode;
    }

    private async Task<T> Owned<T>(Func<CancellationToken, Task<T>> body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require();
        IChildResourceScope child;
        lock (_gate)
        {
            if (_closing || _calls.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            child = _resources!.CreateChild();
            _calls.Add(child);
        }
        T result = default!;
        Exception? failure = null;
        try
        {
            var work = child.Resources.Run(async owned =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                try { Require(); result = await body(linked.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
            });
            await work.Completion.ConfigureAwait(false);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result;
        }
        finally
        {
            await child.DisposeAsync().ConfigureAwait(false);
            lock (_gate) _calls.Remove(child);
        }
    }

    public Task<bool> CloseIdleSessionAsync(SessionId session, CancellationToken token) =>
        Owned(owned => product().SessionControl.CloseIdleSessionAsync(session, owned), token);

    public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token) =>
        Owned(owned => product().ConnectionControl.ReadInvitationAsync(_caller, presentation, owned), token);

    public Task<ProtocolSessionSnapshot> ConnectObservationAsync(Guid observation, CancellationToken token) => Owned(async owned =>
    {
        var core = product();
        var confirmation = core.Peers.ConfirmTarget(_caller, observation);
        try
        {
            var session = await core.ConnectionControl.ConnectAsync(_caller, confirmation, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        }
        finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);

    public Task<ProtocolSessionSnapshot> ConnectSasObservationAsync(Guid observation, ProtocolAuthorizationMode mode, CancellationToken token) => Owned(async owned =>
    {
        var core = product();
        var confirmation = core.Peers.ConfirmTarget(_caller, observation);
        try
        {
            var session = await core.ConnectionControl.ConnectSasAsync(_caller, confirmation, mode, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        }
        finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);

    public Task<bool> ConfirmSasAsync(Guid promptId, CancellationToken token) => Owned(owned =>
    {
        var authority = product().AdmissionAuthority
            ?? throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
        return authority.RespondSasAsync(promptId, accept: true, owned);
    }, token);

    public Task<bool> RejectSasAsync(Guid promptId, CancellationToken token) => Owned(owned =>
    {
        var authority = product().AdmissionAuthority
            ?? throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
        return authority.RespondSasAsync(promptId, accept: false, owned);
    }, token);

    public void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, PakeVerifierSecret verifierRecord)
    {
        Require();
        var authority = product().AdmissionAuthority
            ?? throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
        authority.ProvisionPakeVerifier(parameters, verifierRecord);
    }

    public PakeVerificationWindowSnapshot OpenPakeWindow(string registrationId, ProtocolAuthorizationMode allowedMode,
        int durationSeconds, int maxAttempts)
    {
        Require();
        var authority = product().AdmissionAuthority
            ?? throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
        return authority.OpenPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts);
    }

    public Task<ProtocolSessionSnapshot> ConnectPakeObservationAsync(Guid observation, ReadOnlyMemory<byte> parameters,
        PakeSecretCode code, ProtocolAuthorizationMode mode, CancellationToken token) => Owned(async owned =>
    {
        var core = product();
        var confirmation = core.Peers.ConfirmTarget(_caller, observation);
        try
        {
            var session = await core.ConnectionControl.ConnectPakeAsync(_caller, confirmation, parameters, code, mode, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        }
        finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);

    public Task<ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(SessionId session, Guid observation, CancellationToken token) => Owned(async owned =>
    {
        var core = product();
        var confirmation = core.Peers.ConfirmTarget(_caller, observation);
        try
        {
            return await core.ConnectionControl.AttachSessionPathAsync(_caller, session, confirmation, owned).ConfigureAwait(false);
        }
        finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);

    public Task<ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(SessionId session, TransportProviderId provider, CancellationToken token) =>
        Owned(owned => product().ConnectionControl.AcceptSessionPathAsync(_caller, session, provider, owned), token);

    public Task<bool> DetachSessionPathAsync(SessionId session, ConnectionId connectionId, CancellationToken token) =>
        Owned(owned => product().ConnectionControl.DetachSessionPathAsync(_caller, session, connectionId, owned), token);

    public Task<bool> DisconnectSessionAsync(SessionId session, CancellationToken token = default) => Owned(async owned =>
    {
        var core = product();
        var owner = core.SessionControl.GetActiveSessionOwners()
            .FirstOrDefault(item => item.GetSnapshot().Binding.SessionId == session);
        if (owner is not null)
            core.AdmissionAuthority?.RevokeTemporaryPeer(owner.GetSnapshot().Binding.ExpectedPeer);
        return await core.SessionControl.CloseSessionAsync(session, owned).ConfigureAwait(false);
    }, token);

    public Task<ProtocolSessionSnapshot> ConnectInvitationAsync(string presentation, ProtocolInvitationEndpoint selected, CancellationToken token) =>
        ConnectInvitationAsync(presentation, selected, endpoint => endpoint, token);

    internal Task<ProtocolSessionSnapshot> ConnectUsbInvitationAsync(string presentation, ProtocolInvitationEndpoint selected,
        string selectedSerial, CancellationToken token)
    {
        if (selected.Provider.Value != "transport.usb") throw new ArgumentException("USB invitation required", nameof(selected));
        return ConnectInvitationAsync(presentation, selected,
            endpoint => MoDi.Transports.Usb.UsbAdbConnector.BindInvitationEndpoint(endpoint, selectedSerial), token);
    }

    private Task<ProtocolSessionSnapshot> ConnectInvitationAsync(string presentation, ProtocolInvitationEndpoint selected,
        Func<TransportEndpoint, TransportEndpoint> bindLocalEndpoint, CancellationToken token) => Owned(async owned =>
    {
        var core = product();
        var confirmation = await core.ConnectionControl.ConfirmInvitationAsync(
            _caller, presentation, selected, bindLocalEndpoint, owned).ConfigureAwait(false);
        try
        {
            var session = await core.ConnectionControl.ConnectInvitationAsync(_caller, confirmation, presentation, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        }
        finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);

    public Task<IPeerInvitationLease> CreateInvitationAsync(IReadOnlyList<TransportProviderId> providers, CancellationToken token) =>
        CreateInvitationWithModeAsync(providers, ProtocolAuthorizationMode.LongTerm, token);

    public Task<IPeerInvitationLease> CreateInvitationWithModeAsync(IReadOnlyList<TransportProviderId> providers,
        ProtocolAuthorizationMode mode, CancellationToken token) => Owned<IPeerInvitationLease>(async owned =>
    {
        var core = product();
        var invitation = await core.ConnectionControl.PrepareInvitationAsync(_caller, core.LocalPeer, providers, mode, owned).ConfigureAwait(false);
        try
        {
            var lease = new Invitation(invitation, closed => { lock (_gate) _invitations.Remove(closed); });
            lock (_gate)
            {
                if (_closing || _invitations.Count >= 32) throw new ServiceAccessException(PluginFailureCode.Unavailable);
                _invitations.Add(lease);
            }
            return lease;
        }
        catch { await invitation.DisposeAsync().ConfigureAwait(false); throw; }
    }, token);

    public async Task ListenAsync(TransportProviderId provider, CancellationToken token)
    {
        await Owned(async owned =>
        {
            await product().ConnectionControl.ListenAsync(_caller, provider, (session, _) =>
            {
                if (session.GetLongTermPeer() is { } peer) product().Peers.RememberPeer(peer, null);
                return Task.CompletedTask;
            }, owned).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
    }

    public async Task ForgetPeerAsync(PeerId peer, CancellationToken token)
    {
        await Owned(owned =>
        {
            owned.ThrowIfCancellationRequested();
            var core = product();
            core.AdmissionAuthority?.RevokeTemporaryPeer(peer);
            core.Peers.RevokePeer(peer);
            return Task.FromResult(true);
        }, token).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(CancellationToken token)
    {
        IChildResourceScope[] current;
        lock (_gate) { _closing = true; current = _calls.ToArray(); }
        var errors = new List<Exception>();
        foreach (var child in current) try { await child.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        Invitation[] issued;
        lock (_gate) issued = _invitations.ToArray();
        foreach (var invitation in issued) try { await invitation.CloseAsync(default).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        if (errors.Count > 0) throw new AggregateException("Peer command cleanup incomplete", errors);
    }

    private sealed class Invitation(ConfirmedConnectionDispatcher.OwnedInvitation invitation, Action<Invitation> closed) : IPeerInvitationLease
    {
        private readonly object _gate = new();
        private Task? _stop;
        public ProtocolInvitationDocument Document => invitation.Document;
        public async Task CloseAsync(CancellationToken token)
        {
            Task stopping;
            lock (_gate) stopping = _stop ??= Task.Run(async () => { await invitation.DisposeAsync().ConfigureAwait(false); closed(this); });
            if (token.CanBeCanceled) await stopping.WaitAsync(token).ConfigureAwait(false);
            else await stopping.ConfigureAwait(false);
        }
    }

    private sealed class BorrowedPairingView(PeerConnectionsPlugin owner) : IPairingAdmissionCommands
    {
        public PairingAdmissionSnapshot GetSnapshot() => owner.GetSnapshot();
        public void SetSelectedMode(ProtocolAuthorizationMode mode) => owner.SetSelectedMode(mode);
        public Task<IPeerInvitationLease> CreateInvitationWithModeAsync(IReadOnlyList<TransportProviderId> providers,
            ProtocolAuthorizationMode mode, CancellationToken token) => owner.CreateInvitationWithModeAsync(providers, mode, token);
        public Task<ProtocolSessionSnapshot> ConnectSasObservationAsync(Guid observation, ProtocolAuthorizationMode mode,
            CancellationToken token) => owner.ConnectSasObservationAsync(observation, mode, token);
        public Task<bool> ConfirmSasAsync(Guid promptId, CancellationToken token) => owner.ConfirmSasAsync(promptId, token);
        public Task<bool> RejectSasAsync(Guid promptId, CancellationToken token) => owner.RejectSasAsync(promptId, token);
        public void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, PakeVerifierSecret verifierRecord) =>
            owner.ProvisionPakeVerifier(parameters, verifierRecord);
        public PakeVerificationWindowSnapshot OpenPakeWindow(string registrationId, ProtocolAuthorizationMode allowedMode,
            int durationSeconds, int maxAttempts) => owner.OpenPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts);
        public Task<ProtocolSessionSnapshot> ConnectPakeObservationAsync(Guid observation, ReadOnlyMemory<byte> parameters,
            PakeSecretCode code, ProtocolAuthorizationMode mode, CancellationToken token) =>
            owner.ConnectPakeObservationAsync(observation, parameters, code, mode, token);
        public Task<ProtocolVerifiedPathSnapshot> AttachSessionPathAsync(SessionId session, Guid observation,
            CancellationToken token) => owner.AttachSessionPathAsync(session, observation, token);
        public Task<ProtocolVerifiedPathSnapshot> AcceptSessionPathAsync(SessionId session, TransportProviderId provider,
            CancellationToken token) => owner.AcceptSessionPathAsync(session, provider, token);
        public Task<bool> DetachSessionPathAsync(SessionId session, ConnectionId connectionId, CancellationToken token) =>
            owner.DetachSessionPathAsync(session, connectionId, token);
        public Task<bool> DisconnectSessionAsync(SessionId session, CancellationToken token = default) =>
            owner.DisconnectSessionAsync(session, token);
    }
}
