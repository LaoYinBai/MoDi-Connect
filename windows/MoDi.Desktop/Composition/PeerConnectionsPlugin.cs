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
internal sealed class PeerConnectionsPlugin(Func<NextCoreProductComposition> product) : IPlugin, IPeerConnectionCommands
{
    internal static PluginManifest Declaration => new() { Id = PluginId.Parse("core.client-connections"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.24",
        Roles = [PluginRole.CoreService], PackageDependencies = [new(PluginId.Parse("core.connections"), "*"), new(PluginId.Parse("core.peers"), "*")] };
    private readonly object _gate = new(); private readonly HashSet<IChildResourceScope> _calls = [];
    private readonly HashSet<Invitation> _invitations = [];
    private IResourceScope? _resources; private PluginInstanceId _caller; private bool _closing;
    public Task InitializeAsync(IPluginContext context, CancellationToken token) {
        token.ThrowIfCancellationRequested(); _resources = context.Resources; _caller = context.InstanceId;
        context.Resources.Defer(() => new ValueTask(ReleaseAsync(default))); return Task.CompletedTask;
    }
    private void Require() { lock (_gate) if (_closing || _resources == null || !product().Host.IsCurrentPlugin(_caller)) throw new ServiceAccessException(PluginFailureCode.Unavailable); }
    public PeerDirectorySnapshot GetPeers() { Require(); return product().Peers.GetSnapshot(); }
    public IReadOnlyList<TransportProviderDescriptor> GetProviders() { Require(); return product().Transports.GetProviders(); }
    public IReadOnlyList<ProtocolSessionSnapshot> GetSessions() { Require(); return product().SessionControl.GetProtocolSessions(); }
    private async Task<T> Owned<T>(Func<CancellationToken, Task<T>> body, CancellationToken token) {
        token.ThrowIfCancellationRequested(); Require(); IChildResourceScope child;
        lock (_gate) { if (_closing || _calls.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable); child = _resources!.CreateChild(); _calls.Add(child); }
        T result = default!; Exception? failure = null;
        try {
            var work = child.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                try { Require(); result = await body(linked.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
            });
            await work.Completion.ConfigureAwait(false);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            return result;
        } finally { await child.DisposeAsync().ConfigureAwait(false); lock (_gate) _calls.Remove(child); }
    }
    public Task<bool> CloseIdleSessionAsync(SessionId session, CancellationToken token) => Owned(owned => product().SessionControl.CloseIdleSessionAsync(session, owned), token);
    public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token) => Owned(owned => product().ConnectionControl.ReadInvitationAsync(_caller, presentation, owned), token);
    public Task<ProtocolSessionSnapshot> ConnectObservationAsync(Guid observation, CancellationToken token) => Owned(async owned => {
        var core = product(); var confirmation = core.Peers.ConfirmTarget(_caller, observation);
        try {
            var session = await core.ConnectionControl.ConnectAsync(_caller, confirmation, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        } finally { core.Peers.ClearTarget(_caller, confirmation); }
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
        Func<TransportEndpoint, TransportEndpoint> bindLocalEndpoint, CancellationToken token) => Owned(async owned => {
        var core = product(); var confirmation = await core.ConnectionControl.ConfirmInvitationAsync(
            _caller, presentation, selected, bindLocalEndpoint, owned).ConfigureAwait(false);
        try {
            var session = await core.ConnectionControl.ConnectInvitationAsync(_caller, confirmation, presentation, owned).ConfigureAwait(false);
            if (session.GetLongTermPeer() is { } peer) core.Peers.RememberPeer(peer, null);
            return session.GetSnapshot();
        } finally { core.Peers.ClearTarget(_caller, confirmation); }
    }, token);
    public Task<IPeerInvitationLease> CreateInvitationAsync(IReadOnlyList<TransportProviderId> providers, CancellationToken token) => Owned<IPeerInvitationLease>(async owned => {
        var core = product(); var invitation = await core.ConnectionControl.PrepareInvitationAsync(_caller, core.LocalPeer, providers, owned).ConfigureAwait(false);
        try {
            var lease = new Invitation(invitation, closed => { lock (_gate) _invitations.Remove(closed); });
            lock (_gate) { if (_closing || _invitations.Count >= 32) throw new ServiceAccessException(PluginFailureCode.Unavailable); _invitations.Add(lease); }
            return lease;
        } catch { await invitation.DisposeAsync().ConfigureAwait(false); throw; }
    }, token);
    public async Task ListenAsync(TransportProviderId provider, CancellationToken token) {
        await Owned(async owned => {
            await product().ConnectionControl.ListenAsync(_caller, provider, (session, _) => {
                if (session.GetLongTermPeer() is { } peer) product().Peers.RememberPeer(peer, null);
                return Task.CompletedTask;
            }, owned).ConfigureAwait(false); return true;
        }, token).ConfigureAwait(false);
    }
    public async Task ForgetPeerAsync(PeerId peer, CancellationToken token) { await Owned(owned => { owned.ThrowIfCancellationRequested(); product().Peers.RevokePeer(peer); return Task.FromResult(true); }, token).ConfigureAwait(false); }
    public async Task ReleaseAsync(CancellationToken token) {
        IChildResourceScope[] current; lock (_gate) { _closing = true; current = _calls.ToArray(); }
        var errors = new List<Exception>();
        foreach (var child in current) try { await child.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        Invitation[] issued; lock (_gate) issued = _invitations.ToArray();
        foreach (var invitation in issued) try { await invitation.CloseAsync(default).ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        if (errors.Count > 0) throw new AggregateException("Peer command cleanup incomplete", errors);
    }
    private sealed class Invitation(ConfirmedConnectionDispatcher.OwnedInvitation invitation, Action<Invitation> closed) : IPeerInvitationLease {
        private readonly object _gate = new(); private Task? _stop;
        public ProtocolInvitationDocument Document => invitation.Document;
        public async Task CloseAsync(CancellationToken token) {
            Task stopping; lock (_gate) stopping = _stop ??= Task.Run(async () => { await invitation.DisposeAsync().ConfigureAwait(false); closed(this); });
            if (token.CanBeCanceled) await stopping.WaitAsync(token).ConfigureAwait(false); else await stopping.ConfigureAwait(false);
        }
    }
}
