using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Channels;

/// <summary>Scoped to the host-created business context and its confirmed Session. No caller-supplied Peer,
/// owner, generation, resource scope or physical close authority. Returned leases expire with this service lease.</summary>
public interface IChannelFactory
{
    Task<IChannelLease> OpenAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken cancellationToken);
    /// <summary>Requires genuine approved metadata support; never synthesizes sequence values or casts a generic proxy.</summary>
    Task<IChannelMessageLease> OpenMessagesAsync(ChannelId channel, CapabilityId purpose, ChannelFlowDirection direction, CancellationToken cancellationToken);
}
