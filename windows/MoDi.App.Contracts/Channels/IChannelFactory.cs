using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.App.Contracts.Channels;

/// <summary>Scoped to the host-created business context and its confirmed Session. No caller-supplied Peer,
/// owner, generation, resource scope or physical close authority. Returned leases expire with this service lease.</summary>
public interface IChannelFactory
{
    Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken cancellationToken);
    Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction,
        IReadOnlyList<TransportProviderId> allowedProviders, CancellationToken cancellationToken = default) =>
        Task.FromException<IChannelLease>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_PROVIDER_POLICY"));
    /// <summary>Requires genuine approved metadata support; never synthesizes sequence values or casts a generic proxy.</summary>
    Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken cancellationToken);
    Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction,
        IReadOnlyList<TransportProviderId> allowedProviders, CancellationToken cancellationToken = default) =>
        Task.FromException<IChannelMessageLease>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_PROVIDER_POLICY"));
}
