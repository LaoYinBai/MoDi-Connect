#if MODI_PROTOCOL_INTEGRATION
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

public sealed partial class ApprovedProtocolPlugin
{
    private readonly HashSet<ProtocolIntegrationSession> _sessions = [];
    private readonly CancellationTokenSource _admissionLifetime = new();
    private Task? _sessionCleanup;

    private Task<IProtocolAdmissionLease> AdmitIntegrationAsync(ProtocolAdmissionBinding binding,
        IProtocolAdmissionUsage usage, CancellationToken token)
    {
        PluginInstanceId owner;
        CancellationToken lifetime;
        IProtocolAdmissionAuthority authority;
        ProtocolInvitationIssuer issuer;
        Func<ulong> monotonicClock;
        PeerId localPeer;
        lock (_gate)
        {
            if (!_active || _admissionAuthority is null || _monotonicClock is null || _localPeer is not { } peer ||
                !_artifact.SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.native-abi1"))
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
            owner = _instance;
            lifetime = _admissionLifetime.Token;
            authority = _admissionAuthority;
            issuer = _invitationIssuer!;
            monotonicClock = _monotonicClock;
            localPeer = peer;
        }
        return ProtocolIntegrationAdmission.AdmitCoreAsync(
            localPeer,
            owner,
            authority,
            issuer,
            monotonicClock,
            _wallClock,
            session => RegisterIntegrationSession(owner, session),
            UnregisterIntegrationSession,
            binding,
            usage,
            lifetime,
            token,
            _transportProviders);
    }

    private void RegisterIntegrationSession(PluginInstanceId owner, ProtocolIntegrationSession session)
    {
        lock (_gate)
        {
            if (!_active || _instance != owner || _sessions.Count >= 128)
                throw new InvalidOperationException("Native Session capacity unavailable");
            _sessions.Add(session);
        }
    }

    private void UnregisterIntegrationSession(ProtocolIntegrationSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    private async Task CloseIntegrationSessionsAsync(ProtocolIntegrationSession[] sessions)
    {
        await _admissionLifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(sessions.Select(session => session.CloseAsync(default))).ConfigureAwait(false);
    }
}
#endif
