using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.App.Contracts.Connectivity;
namespace MoDi.App.Contracts.Peers;

/// <summary>Explicit selected-UI commands, not discovery authority or an ordinary plugin service.
/// IDs/endpoints never authenticate peers. The approved protocol alone grants authenticated state.</summary>
public interface IPeerConnectionCommands : IHostControl
{
    PeerDirectorySnapshot GetPeers();
    IReadOnlyList<TransportProviderDescriptor> GetProviders();
    IReadOnlyList<ProtocolSessionSnapshot> GetSessions();
    /// <summary>True when closed/already absent; false while any business reservation/Channel is still owned. No forced disconnect.</summary>
    Task<bool> CloseIdleSessionAsync(SessionId session, CancellationToken cancellationToken);
    Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken cancellationToken);
    Task<ProtocolSessionSnapshot> ConnectObservationAsync(Guid observation, CancellationToken cancellationToken);
    Task<ProtocolSessionSnapshot> ConnectInvitationAsync(string presentation, ProtocolInvitationEndpoint selected, CancellationToken cancellationToken);
    Task<IPeerInvitationLease> CreateInvitationAsync(IReadOnlyList<TransportProviderId> providers, CancellationToken cancellationToken);
    Task ListenAsync(TransportProviderId provider, CancellationToken cancellationToken);
    Task ForgetPeerAsync(PeerId peer, CancellationToken cancellationToken);
}
/// <summary>Closes only this issued invitation; authenticated Sessions and unrelated listeners survive.</summary>
public interface IPeerInvitationLease : IHostControl
{
    ProtocolInvitationDocument Document { get; }
    Task CloseAsync(CancellationToken cancellationToken);
}
