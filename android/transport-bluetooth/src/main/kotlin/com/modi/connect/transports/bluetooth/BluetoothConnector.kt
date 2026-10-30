package com.modi.connect.transports.bluetooth

import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.util.UUID
import java.util.concurrent.atomic.AtomicReference

/** Explicit target only. A paired address is reachability, not NextCore authenticated identity. */
class BluetoothConnector(private val factory: IBluetoothSocketFactory) : ITransport, ITransportConnector {
    override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("transport.bluetooth"), TransportDeliveryMode.ByteStream, 65536)
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        currentCoroutineContext().ensureActive()
        val target = Regex("rfcomm://([0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5})/([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})").matchEntire(request.endpoint.value)
            ?: throw IllegalArgumentException("Explicit RFCOMM address and service required")
        require(request.generation.value > 0)
        val native = factory.create(target.groupValues[1].uppercase(), UUID.fromString(target.groupValues[2]))
        val acquired = AtomicReference<BluetoothStreamConnection?>()
        val root = SupervisorJob()
        val connecting = CoroutineScope(root + Dispatchers.IO).async {
            native.connect()
            BluetoothStreamConnection(native, descriptor).also { acquired.set(it) }
        }
        try { val result = connecting.await(); currentCoroutineContext().ensureActive(); return result }
        catch (error: Exception) {
            withContext(NonCancellable) {
                try { native.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) }
                connecting.join()
                try { acquired.get()?.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) }
            }
            throw error
        } finally { root.complete() }
    }
}
