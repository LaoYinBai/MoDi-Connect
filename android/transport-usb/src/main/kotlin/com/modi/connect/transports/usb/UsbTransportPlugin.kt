package com.modi.connect.transports.usb

import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.emitAll

/** Restart-only USB root; no ADB process or application handshake on Android. */
class UsbTransportPlugin(private val localPort: Int) : IPlugin, ITransport, ITransportListener, ITransportPreparation {
    init { require(localPort in 0..65535) }
    private val gate = Any()
    private var initialized = false
    private var stopping = false
    private var listener: UsbLoopbackListener? = null
    val listeningPort: Int? get() = synchronized(gate) { listener?.port }
    override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.usb"), TransportDeliveryMode.ByteStream, 65536)
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("builtin.transport.usb"), "modi.core", "0.1.0", "^0.1.5",
            deployment = PluginDeployment.SingleEnd, roles = listOf(PluginRole.Transport), providedCapabilities = listOf(CapabilityId.parse("transport.usb")))
    }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        synchronized(gate) {
            check(!initialized && !stopping) { "USB provider cannot be reinitialized" }
            context.resources.defer { stop() }; listener = UsbLoopbackListener(localPort); initialized = true
        }
    }
    override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> {
        currentCoroutineContext().ensureActive()
        return synchronized(gate) {
            check(initialized && !stopping) { "USB provider unavailable" }
            val port = checkNotNull(listener).port
            listOf(TransportEndpoint.parse("usb://loopback/tcp/$port"))
        }
    }

    override fun accept(): Flow<ITransportConnection> = flow {
        val current = synchronized(gate) { check(initialized && !stopping) { "USB provider unavailable" }; checkNotNull(listener) }
        emitAll(current.accept())
    }
    override suspend fun release() { stop() }
    private suspend fun stop() {
        val current = synchronized(gate) { stopping = true; listener }
        current?.close() // Listener retains its cleanup task; cancellation cannot fake closure.
    }
}
