using System.Text;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;
public sealed partial class ConfirmedConnectionDispatcher
{
    private IProtocolPairingControl RequirePairing(PluginInstanceId caller)
    {
        lock (_gate) if (_closing || _resources == null) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        if (!isCurrentCaller(caller)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        var status = protocol.GetSnapshot();
        if (status.Failure != null || !status.SupportedFeatures.Any(item => item.CapabilityId.Value == "protocol.invitations" && item.ContractVersion == "0.1.0") || protocol is not IProtocolPairingControl pairing)
            throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS");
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
        var pairing = RequirePairing(caller);
        if (string.IsNullOrWhiteSpace(presentation) || presentation.Contains('\0') || Encoding.UTF8.GetByteCount(presentation) > 65536) throw new ArgumentException("Invalid invitation presentation");
        await using var call = _resources!.CreateChild(); ProtocolInvitationTarget? result = null; Exception? failure = null;
        var work = call.Resources.Run(async owned => {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
            try { result = await pairing.ReadInvitationAsync(presentation, linked.Token).ConfigureAwait(false); }
            catch (Exception error) { failure = error; }
        });
        await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); RequirePairing(caller);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        var target = result ?? throw new InvalidDataException("Missing parsed invitation"); ValidateExpiry(target.ExpiresAt); ValidateEndpoints(target.Endpoints);
        if (!PeerId.TryParse(target.ExpectedPeer.Value, out _)) throw new InvalidDataException("Invalid expected Peer");
        return target with { Endpoints = Array.AsReadOnly(target.Endpoints.ToArray()) };
    }
    public async Task<OwnedInvitation> PrepareInvitationAsync(PluginInstanceId caller, PeerId localPeer, IReadOnlyList<TransportProviderId> providers, CancellationToken token)
    {
        _ = RequirePairing(caller); // Missing approved protocol must not create Groups/open radio/listeners.
        if (providers.Count is 0 or > 8 || providers.Distinct().Count() != providers.Count) throw new ArgumentException("Explicit unique providers required");
        var endpoints = new List<ProtocolInvitationEndpoint>();
        foreach (var provider in providers)
            foreach (var endpoint in await transports.PrepareLocalEndpointsAsync(provider, token).ConfigureAwait(false)) endpoints.Add(new(provider, endpoint));
        return await CreateInvitationAsync(caller, localPeer, endpoints, token).ConfigureAwait(false);
    }
    public async Task<Guid> ConfirmInvitationAsync(PluginInstanceId caller, string presentation, ProtocolInvitationEndpoint selected, CancellationToken token)
    {
        var target = await ReadInvitationAsync(caller, presentation, token).ConfigureAwait(false);
        if (!target.Endpoints.Contains(selected)) throw new ServiceAccessException(PluginFailureCode.Unauthorized);
        RequirePairing(caller); token.ThrowIfCancellationRequested();
        return (confirmInvitation ?? throw new ServiceAccessException(PluginFailureCode.Unavailable))(caller, target.ExpectedPeer, selected, target.ExpiresAt);
    }
    public async Task<OwnedInvitation> CreateInvitationAsync(PluginInstanceId caller, PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, CancellationToken token)
    {
        var pairing = RequirePairing(caller); ValidateEndpoints(endpoints);
        if (!PeerId.TryParse(localPeer.Value, out _)) throw new ArgumentException("Invalid local Peer");
        var call = _resources!.CreateChild(); ProtocolInvitationDocument? result = null; Exception? failure = null;
        try
        {
            var work = call.Resources.Run(async owned => {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(owned, token);
                try { result = await pairing.CreateInvitationAsync(localPeer, Array.AsReadOnly(endpoints.ToArray()), DateTimeOffset.UtcNow.AddMinutes(2), call.Resources, linked.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
            });
            await work.Completion.ConfigureAwait(false); token.ThrowIfCancellationRequested(); RequirePairing(caller);
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            var document = result ?? throw new InvalidDataException("Missing invitation"); ValidateExpiry(document.ExpiresAt);
            if (string.IsNullOrWhiteSpace(document.Presentation) || document.Presentation.Contains('\0') || Encoding.UTF8.GetByteCount(document.Presentation) > 65536) throw new InvalidDataException("Invalid invitation presentation");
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
