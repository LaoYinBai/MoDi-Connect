package com.modi.connect.transports.lan

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.net.*

/** LAN-only raw datagrams. Host confirms a target before dispatch; intent is not authorization.
 * No protocol/P2P/discovery probe. Current adapter accepts literal IPv4 destinations only. */
class LanUdpConnector internal constructor(private val maximumSendBytes: Int, private val receiveQueueCapacity: Int,
    private val createSocket: () -> DatagramSocket) : ITransport, ITransportConnector {
    constructor(maximumSendBytes: Int = 1200, receiveQueueCapacity: Int = 64) : this(maximumSendBytes, receiveQueueCapacity, { DatagramSocket() })
    init { require(maximumSendBytes in 1..65507 && receiveQueueCapacity in 1..256) }
    override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.lan"), TransportDeliveryMode.Message, maximumSendBytes)
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        val produced = java.util.concurrent.atomic.AtomicReference<ITransportConnection?>()
        try {
            return withContext(Dispatchers.IO) {
                ensureActive(); require((request.expectedPeer == null || (PeerId.tryParse(request.expectedPeer!!.value) != null && request.expectedPeer!!.value.none(Char::isISOControl))) && (request.intent != ConnectionIntent.TrustedReconnect || request.expectedPeer != null) && request.generation.value > 0)
                val endpoint = LanEndpoint.parse(request.endpoint.value); val socket = createSocket()
                try {
                    socket.connect(endpoint)
                    LanUdpConnection(socket, descriptor, receiveQueueCapacity).also(produced::set)
                } catch (error: Exception) { socket.close(); throw error }
            }
        } catch (error: Exception) {
            // Prompt cancellation at dispatcher return can discard a successfully constructed resource.
            withContext(NonCancellable) {
                try { produced.get()?.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) }
            }
            throw error
        }
    }
}
