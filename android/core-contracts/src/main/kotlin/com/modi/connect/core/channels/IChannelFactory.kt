package com.modi.connect.core.channels

import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException

/** Bound to the host-created business context and confirmed Session. No supplied owner/Peer/generation/scope
 * or physical close authority. Returned leases expire with this service lease. */
interface IChannelFactory {
    suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease
    suspend fun open(
        channel: ChannelId,
        purpose: CapabilityId,
        direction: ChannelFlowDirection,
        allowedProviders: List<TransportProviderId>,
    ): IChannelLease = throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_PROVIDER_POLICY")
    /** Genuine metadata only; never derive sequence numbers from arrival order or cast a generic service proxy. */
    suspend fun openMessages(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelMessageLease
    suspend fun openMessages(
        channel: ChannelId,
        purpose: CapabilityId,
        direction: ChannelFlowDirection,
        allowedProviders: List<TransportProviderId>,
    ): IChannelMessageLease = throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_PROVIDER_POLICY")
}
