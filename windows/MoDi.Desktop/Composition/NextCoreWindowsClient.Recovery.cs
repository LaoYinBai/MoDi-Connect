using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Sessions;
using MoDi.State;

namespace MoDi.Desktop.Composition;
internal sealed partial class NextCoreWindowsClient
{
    private const string RecoveryScope = "client.audio";
    private readonly Channel<bool> _recoverySignals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private IOwnedWork? _recoveryWorker;
    private DurableRecoveryOperation? _recovery;
    private ConfirmedConnectionDispatcher.RetainedTarget? _reconnectTarget;
    private void StartRecoveryOwner(IResourceScope resources)
    {
        _recoveryWorker = resources.Run(async token => {
            await foreach (var _ in _recoverySignals.Reader.ReadAllAsync(token).ConfigureAwait(false)) {
                var episode = _recovery;
                if (episode == null || _closing || _session?.GetSnapshot().Phase == ProtocolSessionPhase.Authenticated) continue;
                try {
                    lock (_gate) {
                        if (!ReferenceEquals(_recovery, episode)) continue;
                        var phase = product().State.GetSnapshot().Recoveries.Single(item => item.Scope == RecoveryScope).Phase;
                        if (phase is not (MoDi.State.RecoveryPhase.Allowed or MoDi.State.RecoveryPhase.Succeeded)) continue;
                        if (episode.SuccessfulAttempt != null) { episode = episode.ContinueAfterSuccess(); _recovery = episode; }
                    }
                    await episode.RunAsync().ConfigureAwait(false);
                    if (product().State.GetSnapshot().Recoveries.Single(item => item.Scope == RecoveryScope).Phase == MoDi.State.RecoveryPhase.Exhausted)
                        _error = "RECONNECT_EXHAUSTED";
                } catch (Exception error) {
                    _error = "RECONNECT_CLEANUP_INCOMPLETE";
                    MoDi.Core.Infrastructure.Log.D("Recovery", "Recovery owner retained failure: " + error.GetType().Name);
                }
                Publish();
            }
        });
    }
    private void RequestRecoveryIfNeeded()
    {
        var episode = _recovery;
        if (_closing || episode == null || episode.IsRunning || _session?.GetSnapshot().Phase == ProtocolSessionPhase.Authenticated) return;
        var phase = product().State.GetSnapshot().Recoveries.Single(item => item.Scope == RecoveryScope).Phase;
        if (phase is MoDi.State.RecoveryPhase.Allowed or MoDi.State.RecoveryPhase.Succeeded) _recoverySignals.Writer.TryWrite(true);
    }
    private void ArmRecovery(Guid confirmation, ProtocolSessionOwner session, BusinessInstanceRequest business)
    {
        var core = product(); var binding = session.GetSnapshot().Binding;
        if (core.AudioClient.Prepared != business || !ReferenceEquals(_session, session)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var cap = core.ConnectionControl.RetainAuthenticatedTarget(_owner, confirmation, session);
        var provider = cap.Provider;
        try {
            core.State.BeginManualRecovery(RecoveryScope, binding.ExpectedPeer, provider);
            var target = new RecoveryTarget(binding.ExpectedPeer, binding.SessionId, business.Id, business.Generation, provider);
            var notifications = new Platform.Notifications.WindowsRecoveryNotificationSink(target);
            var ownedRequests = new HashSet<BusinessInstanceId> { business.Id };
            _reconnectTarget = cap;
            _recovery = new(core.State, RecoveryScope,
                () => !_closing && ReferenceEquals(_reconnectTarget, cap) && core.Host.IsCurrentPlugin(_owner) &&
                    core.Peers.GetSnapshot().Peers.Any(item => item.Id == binding.ExpectedPeer && item.Trust == PeerTrustState.Remembered),
                token => {
                    var request = core.AudioClient.Prepared;
                    lock (ownedRequests) if (request == null || !ownedRequests.Contains(request.Id)) return Task.CompletedTask;
                    return core.AudioClient.StopPreparedAsync(request, token);
                },
                async token => {
                    token.ThrowIfCancellationRequested();
                    var recovered = await core.ConnectionControl.ConnectRetainedAsync(_owner, cap, token).ConfigureAwait(false);
                    try { await AcceptSession(recovered, token, request => { lock (ownedRequests) ownedRequests.Add(request.Id); }).ConfigureAwait(false); _error = null; return true; }
                    catch { throw; }
                }, () => notifications.NotifyExhausted(target));
        } catch { core.ConnectionControl.ReleaseRetainedTarget(_owner, cap); throw; }
    }
    private async Task StopRecoveryOwnerAsync()
    {
        DurableRecoveryOperation? episode; ConfirmedConnectionDispatcher.RetainedTarget? target;
        lock (_gate) { episode = _recovery; _recovery = null; target = _reconnectTarget; _reconnectTarget = null; }
        try { if (episode != null) await episode.StopAsync().ConfigureAwait(false); }
        finally { if (target != null) product().ConnectionControl.ReleaseRetainedTarget(_owner, target); }
    }
}
