using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;
public sealed partial class ConfirmedConnectionDispatcher
{
    private sealed record CompletedTarget(PluginInstanceId Caller, ConfirmedPeerTarget Target, ProtocolSessionOwner Session);
    private readonly Dictionary<ConnectionId, CompletedTarget> _connected = [];
    private readonly HashSet<RetainedTarget> _retained = [];
    /// <summary>In-memory, dispatcher-minted reconnect capability. It is not serializable trust,
    /// an address match, a discovered device or a Session/physical-close authority.</summary>
    public sealed class RetainedTarget : IHostControl
    {
        internal RetainedTarget(PluginInstanceId caller, ConfirmedPeerTarget target) { Caller = caller; Target = target; }
        internal PluginInstanceId Caller { get; }
        internal ConfirmedPeerTarget Target { get; }
        public TransportProviderId Provider => Target.Provider;
        public PeerId VerifiedPeer => Target.ExpectedPeer!.Value;
    }
    private void RememberConnected(PluginInstanceId caller, ConfirmedPeerTarget target, ProtocolSessionOwner session)
    {
        lock (_gate) {
            foreach (var key in _connected.Where(item => item.Value.Session.GetSnapshot().Phase == ProtocolSessionPhase.Closed).Select(item => item.Key).ToArray()) _connected.Remove(key);
            if (_closing || _connected.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            _connected.Add(session.GetSnapshot().Binding.ConnectionId, new(caller, target, session));
        }
    }
    public RetainedTarget RetainAuthenticatedTarget(PluginInstanceId caller, Guid confirmation, ProtocolSessionOwner session)
    {
        var state = session.GetSnapshot();
        if (session.GetLongTermPeer() != state.Binding.ExpectedPeer)
            throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        lock (_gate) {
            if (_closing || _retained.Count >= 128 || state.Phase != ProtocolSessionPhase.Authenticated || !protocol.IsCurrentAuthenticated(state.Binding) ||
                !isCurrentCaller(caller) || !_connected.TryGetValue(state.Binding.ConnectionId, out var completed) || completed.Caller != caller || completed.Target.ConfirmationId != confirmation || !ReferenceEquals(completed.Session, session) ||
                !peers.GetSnapshot().Peers.Any(item => item.Id == state.Binding.ExpectedPeer && item.Trust == PeerTrustState.Remembered))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            var retained = new RetainedTarget(caller, completed.Target with { ConfirmationId = Guid.NewGuid(), ExpectedPeer = state.Binding.ExpectedPeer });
            _retained.Add(retained); return retained;
        }
    }
    private ConfirmedPeerTarget RequireRetained(PluginInstanceId caller, RetainedTarget target)
    {
        lock (_gate) {
            if (_closing || !_retained.Contains(target) || target.Caller != caller || !isCurrentCaller(caller) ||
                !peers.GetSnapshot().Peers.Any(item => item.Id == target.Target.ExpectedPeer && item.Trust == PeerTrustState.Remembered))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            return target.Target;
        }
    }
    public Task<ProtocolSessionOwner> ConnectRetainedAsync(PluginInstanceId caller, RetainedTarget target, CancellationToken token) =>
        ConnectCoreAsync(caller, () => RequireRetained(caller, target), ConnectionIntent.TrustedReconnect, token);
    public void ReleaseRetainedTarget(PluginInstanceId caller, RetainedTarget target)
    { lock (_gate) { if (target.Caller != caller) throw new ServiceAccessException(PluginFailureCode.Unauthorized); _retained.Remove(target); } }
}
