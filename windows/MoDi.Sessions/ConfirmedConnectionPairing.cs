using System.Text;
using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;
public sealed partial class ConfirmedConnectionDispatcher
{
    private const int MaxInvitationBytes = 65_536;
    private static readonly Encoding InvitationEncoding = new UTF8Encoding(false, true);
    private readonly Dictionary<Guid, byte[]> _confirmedInvitations = [];

    private static bool IsValidInvitationPresentation(string presentation)
    {
        if (presentation is null || presentation.Length > MaxInvitationBytes || string.IsNullOrWhiteSpace(presentation) || presentation.Contains('\0'))
            return false;
        try { return InvitationEncoding.GetByteCount(presentation) <= MaxInvitationBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    private IProtocolPairingControl RequirePairing(PluginInstanceId caller, bool preview = false)
    {
        lock (_gate) if (_closing || _resources == null) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var status = protocol.GetSnapshot();
        bool Supports(string capability) => status.SupportedFeatures.Any(item =>
            item.CapabilityId.Value == capability && item.ContractVersion == "0.1.0");
        bool available = (status.Failure == null && Supports("protocol.invitations")) ||
            (preview && Supports("protocol.invitation-preview"));
        if (!available || protocol is not IProtocolPairingControl pairing)
            throw new ProtocolCapabilityUnavailableException(status.Failure?.Diagnostic ?? "APPROVED_PROTOCOL_MISSING_INVITATIONS");
        return pairing;
    }
    private static void ValidateExpiry(DateTimeOffset expires)
    { var now = DateTimeOffset.UtcNow; if (expires <= now || expires > now.AddMinutes(10)) throw new InvalidDataException("Invalid invitation expiry"); }
    private void ValidateEndpoints(IReadOnlyList<ProtocolInvitationEndpoint> endpoints)
    {
        var providers = transports.GetProviders().Select(item => item.Id).ToHashSet();
        if (endpoints.Count is 0 or > 8 || endpoints.Distinct().Count() != endpoints.Count ||
            endpoints.Any(item => !providers.Contains(item.Provider) || string.IsNullOrWhiteSpace(item.Endpoint.Value))) throw new InvalidDataException("Unsupported invitation endpoints");
    }
    public async Task<ProtocolInvitationTarget> ReadInvitationAsync(PluginInstanceId caller, string presentation, CancellationToken token)
    {
        var pairing = RequirePairing(caller, preview: true);
        if (!IsValidInvitationPresentation(presentation)) throw new ArgumentException("Invalid invitation presentation");
        await using var call = _resources!.CreateChild(); ProtocolInvitationTarget? result = null; Exception? failure = null;
        var work = call.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            try { result = await pairing.ReadInvitationAsync(presentation, linked.Token).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
        });
        await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); RequirePairing(caller, preview: true);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        var target = result ?? throw new InvalidDataException("Missing parsed invitation"); ValidateExpiry(target.ExpiresAt); ValidateEndpoints(target.Endpoints);
        if (!PeerId.TryParse(target.ExpectedPeer.Value, out _)) throw new InvalidDataException("Invalid expected Peer");
        return target with { Endpoints = Array.AsReadOnly(target.Endpoints.ToArray()) };
    }
    public Task<OwnedInvitation> PrepareInvitationAsync(PluginInstanceId caller, PeerId localPeer,
        IReadOnlyList<TransportProviderId> providers, CancellationToken token) =>
        PrepareInvitationAsync(caller, localPeer, providers, ProtocolAuthorizationMode.LongTerm, token);

    public async Task<OwnedInvitation> PrepareInvitationAsync(PluginInstanceId caller, PeerId localPeer,
        IReadOnlyList<TransportProviderId> providers, ProtocolAuthorizationMode mode, CancellationToken token)
    {
        _ = RequirePairing(caller); // Missing approved protocol must not create Groups/open radio/listeners.
        if (providers.Count is 0 or > 8 || providers.Distinct().Count() != providers.Count) throw new ArgumentException("Explicit unique providers required");
        var endpoints = new List<ProtocolInvitationEndpoint>();
        foreach (var provider in providers)
            foreach (var endpoint in await transports.PrepareLocalEndpointsAsync(provider, token).ConfigureAwait(false)) endpoints.Add(new(provider, endpoint));
        return await CreateInvitationAsync(caller, localPeer, endpoints, mode, token).ConfigureAwait(false);
    }
    public Task<Guid> ConfirmInvitationAsync(PluginInstanceId caller, string presentation, ProtocolInvitationEndpoint selected, CancellationToken token) =>
        ConfirmInvitationAsync(caller, presentation, selected, endpoint => endpoint, token);

    public async Task<Guid> ConfirmInvitationAsync(PluginInstanceId caller, string presentation, ProtocolInvitationEndpoint selected,
        Func<TransportEndpoint, TransportEndpoint> bindLocalEndpoint, CancellationToken token)
    {
        RequirePairing(caller);
        var target = await ReadInvitationAsync(caller, presentation, token).ConfigureAwait(false);
        if (!target.Endpoints.Contains(selected)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        RequirePairing(caller); token.ThrowIfCancellationRequested();
        var bound = new ProtocolInvitationEndpoint(selected.Provider, bindLocalEndpoint(selected.Endpoint));
        var digest = InvitationDigest(presentation);
        lock (_gate)
        {
            if (_closing) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var current = peers.GetSnapshot().Targets.Select(item => item.ConfirmationId).ToHashSet();
            foreach (var stale in _confirmedInvitations.Keys.Where(id => !current.Contains(id)).ToArray()) _confirmedInvitations.Remove(stale);
            if (_confirmedInvitations.Count >= 128) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            Guid id = (confirmInvitation ?? throw new ServiceAccessException(PluginFailureCode.Unavailable))(caller, target.ExpectedPeer, bound, target.ExpiresAt);
            _confirmedInvitations.Add(id, digest);
            return id;
        }
    }

    private static byte[] InvitationDigest(string presentation)
    {
        if (!IsValidInvitationPresentation(presentation))
            throw new ArgumentException("Invalid invitation presentation");
        byte[] bytes = InvitationEncoding.GetBytes(presentation);
        try { return SHA256.HashData(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public Task<ProtocolSessionOwner> ConnectInvitationAsync(PluginInstanceId caller, Guid confirmation,
        string presentation, CancellationToken token)
    {
        RequirePairing(caller);
        var digest = InvitationDigest(presentation);
        return ConnectCoreAsync(caller, () => RequireExplicitTarget(caller, confirmation, digest),
            ConnectionIntent.ExplicitTarget, token, presentation);
    }

    private ConfirmedPeerTarget RequireExplicitTarget(PluginInstanceId caller, Guid id, byte[]? digest)
    {
        lock (_gate)
        {
            if (_closing) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var target = Require(caller, id);
            var isInvitation = _confirmedInvitations.TryGetValue(id, out var captured);
            if (isInvitation != (digest is not null) || (digest is not null && !CryptographicOperations.FixedTimeEquals(captured!, digest)))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            return target;
        }
    }
    public Task<OwnedInvitation> CreateInvitationAsync(PluginInstanceId caller, PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, CancellationToken token) =>
        CreateInvitationAsync(caller, localPeer, endpoints, ProtocolAuthorizationMode.LongTerm, token);

    public async Task<OwnedInvitation> CreateInvitationAsync(PluginInstanceId caller, PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, ProtocolAuthorizationMode mode, CancellationToken token)
    {
        var pairing = RequirePairing(caller); ValidateEndpoints(endpoints);
        if (!PeerId.TryParse(localPeer.Value, out _)) throw new ArgumentException("Invalid local Peer");
        var call = _resources!.CreateChild(); ProtocolInvitationDocument? result = null; Exception? failure = null;
        try
        {
            var work = call.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                try { result = await pairing.CreateInvitationAsync(localPeer, Array.AsReadOnly(endpoints.ToArray()), DateTimeOffset.UtcNow.AddMinutes(2), mode, call.Resources, linked.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
            });
            await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); RequirePairing(caller);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            var document = result ?? throw new InvalidDataException("Missing invitation"); ValidateExpiry(document.ExpiresAt);
            if (!IsValidInvitationPresentation(document.Presentation)) throw new InvalidDataException("Invalid invitation presentation");
            return new(document, call);
        }
        catch { await call.DisposeAsync().ConfigureAwait(false); throw; }
    }
    /// <summary>Issuer-only lifetime. Closing it never closes an authenticated Session or another invitation.</summary>
    public sealed class OwnedInvitation(ProtocolInvitationDocument document, IChildResourceScope resources) : IAsyncDisposable
    {
        public ProtocolInvitationDocument Document { get; } = document;
        public ValueTask DisposeAsync() => resources.DisposeAsync();
    }
}
