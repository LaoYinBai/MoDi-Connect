package com.modi.connect.core.transports

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.ExecutionGeneration
import com.modi.connect.core.plugins.TransportProviderId
import kotlinx.coroutines.flow.Flow

enum class TransportDeliveryMode { Message, ByteStream }
enum class TransportConnectionState { Connecting, Connected, Closing, Closed, Failed }
enum class ConnectionIntent { ExplicitTarget, QrConfirmedTarget, TrustedReconnect }

data class TransportProviderDescriptor(
    val id: TransportProviderId, val deliveryMode: TransportDeliveryMode, val maximumSendBytes: Int,
) {
    init { require(maximumSendBytes > 0) { "Maximum send size must be positive" } }
}

/** Reachability only; endpoint/display text is not authenticated peer identity. */
data class TransportObservation(val endpoint: TransportEndpoint, val displayName: String?)

/** Host must check authorization before dispatch; intent is diagnostic, not an access token. */
data class TransportConnectRequest(val expectedPeer: PeerId?, val endpoint: TransportEndpoint,
    val intent: ConnectionIntent, val generation: ExecutionGeneration)

interface ITransport { val descriptor: TransportProviderDescriptor }

/** Optional passive role, never connects/pairs to identify a candidate. */
interface ITransportDiscovery { suspend fun discover(): List<TransportObservation> }
interface ITransportConnector { suspend fun connect(request: TransportConnectRequest): ITransportConnection }
interface ITransportListener { fun accept(): Flow<ITransportConnection> }
