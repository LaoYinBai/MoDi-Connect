using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Protocols;

public sealed record ProtocolInvitationEndpoint(TransportProviderId Provider, TransportEndpoint Endpoint);
/// <summary>Local presentation data, not authentication evidence. The approved protocol owns serialization.</summary>
public sealed record ProtocolInvitationDocument(string Presentation, DateTimeOffset ExpiresAt);
/// <summary>A parsed invitation locks an expected target only. OpenSession must still authenticate that exact Peer.</summary>
public sealed record ProtocolInvitationTarget(PeerId ExpectedPeer, IReadOnlyList<ProtocolInvitationEndpoint> Endpoints, DateTimeOffset ExpiresAt);
public interface IProtocolPairingControl : IHostControl
{
    /// <summary>Any issuer keys/state/tasks belong to this scope and expire/revoke with it; no transport is opened.</summary>
    Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId localPeer, IReadOnlyList<ProtocolInvitationEndpoint> endpoints,
        DateTimeOffset expiresAt, IResourceScope resources, CancellationToken cancellationToken);
    /// <summary>Bounded local parse/validation only, never discovery, connection, installation or authenticated state.</summary>
    Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken cancellationToken);
}
