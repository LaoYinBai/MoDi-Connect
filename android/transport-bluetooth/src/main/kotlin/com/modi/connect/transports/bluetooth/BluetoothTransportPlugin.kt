package com.modi.connect.transports.bluetooth

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import java.util.concurrent.atomic.AtomicReference

/** Restart-only root. Owns pending creation and returned streams until actual I/O teardown. */
class BluetoothTransportPlugin(private val connector: BluetoothConnector) : IPlugin, ITransport, ITransportConnector {
    private val gate = Any()
    private val root = SupervisorJob()
    private val scope = CoroutineScope(root + Dispatchers.IO)
    private val pending = mutableSetOf<Deferred<OwnedConnection>>()
    private val owned = mutableSetOf<OwnedConnection>()
    private var initialized = false
    private var stopping: Deferred<Unit>? = null
    override val descriptor get() = connector.descriptor
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("builtin.transport.bluetooth"), "modi.core", "0.1.0", "^0.1.5",
            deployment = PluginDeployment.SingleEnd, roles = listOf(PluginRole.Transport), providedCapabilities = listOf(CapabilityId.parse("transport.bluetooth")))
    }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        synchronized(gate) { check(!initialized && stopping == null); context.resources.defer { stop() }; initialized = true }
    }
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        currentCoroutineContext().ensureActive()
        val acquired = AtomicReference<OwnedConnection?>()
        val operation = synchronized(gate) {
            check(initialized && stopping == null && owned.size + pending.size < 128) { "Bluetooth provider unavailable or budget exceeded" }
            scope.async(start = CoroutineStart.LAZY) {
                val child = OwnedConnection(connector.connect(request)); acquired.set(child)
                synchronized(gate) { owned.add(child) }
                currentCoroutineContext().ensureActive()
                check(child.state == TransportConnectionState.Connected) { "Closed Bluetooth creation result" }
                child
            }.also { pending.add(it) }
        }
        operation.start()
        try {
            val result = operation.await(); currentCoroutineContext().ensureActive()
            synchronized(gate) { check(stopping == null && result.state == TransportConnectionState.Connected) { "Late Bluetooth result after shutdown" } }
            return result
        }
        catch (error: Exception) {
            withContext(NonCancellable) {
                operation.cancel(); operation.join()
                try { acquired.get()?.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) }
            }
            throw error
        } finally { synchronized(gate) { pending.remove(operation) } }
    }
    override suspend fun release() { stop() }
    private suspend fun stop() {
        val operation = synchronized(gate) {
            stopping ?: run {
                val creations = pending.toList(); val existing = owned.toList(); val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        root.cancel()
                        val failures = mutableListOf<Throwable>()
                        supervisorScope {
                            val closes = existing.associateWith { async { runCatching { it.close() }.exceptionOrNull() } }.toMutableMap()
                            creations.joinAll(); root.join()
                            synchronized(gate) { owned.toList() }.forEach { child -> if (child !in closes) closes[child] = async { runCatching { child.close() }.exceptionOrNull() } }
                            closes.values.forEach { it.await()?.let(failures::add) }
                        }
                        if (failures.isNotEmpty()) throw IllegalStateException("Bluetooth cleanup did not converge", failures.first()).also { failure -> failures.drop(1).forEach(failure::addSuppressed) }
                    } finally { cleanup.complete() }
                }.also { stopping = it }
            }
        }
        operation.start(); operation.await()
    }
    private inner class OwnedConnection(private val inner: ITransportConnection) : ITransportConnection {
        private val closeGate = Any(); private var closing: Deferred<Unit>? = null
        override val id get() = inner.id
        override val descriptor get() = inner.descriptor
        override val state get() = inner.state
        override suspend fun send(payload: ByteArray) = inner.send(payload)
        override fun receive(): Flow<ByteArray> = inner.receive()
        override suspend fun close() {
            val operation = synchronized(closeGate) {
                closing ?: run {
                    val cleanup = SupervisorJob()
                    CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                        try { inner.close(); check(inner.state == TransportConnectionState.Closed); synchronized(gate) { owned.remove(this@OwnedConnection) }; Unit }
                        finally { cleanup.complete() }
                    }.also { closing = it }
                }
            }
            operation.start(); operation.await()
        }
    }
}
