package com.modi.connect.transports.lan.android

import android.content.Context
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.lan.LanTransportPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow

/** Android composition only. Portable LAN sockets never import Android NSD or legacy application code. */
class AndroidLanTransportPlugin private constructor(private val transport: LanTransportPlugin,
    private val discovery: AndroidLanDiscovery) : IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportDiscovery {
    constructor(context: Context) : this(LanTransportPlugin(), AndroidLanDiscovery(context))
    constructor(context: Context, listenAddress: String, listenPort: Int) : this(LanTransportPlugin(listenAddress, listenPort), AndroidLanDiscovery(context))
    private val gate = Any()
    private var stopping: Deferred<Unit>? = null
    override val descriptor get() = transport.descriptor
    val listeningPort get() = transport.listeningPort
    val discoveryState get() = discovery.state
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        context.resources.defer { release() }
        transport.initialize(context)
        discovery.start()
    }
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
        check(discoveryState == LanDiscoveryState.Active) { "LAN provider is not active" }
        return transport.connect(request)
    }
    override fun accept(): Flow<ITransportConnection> = transport.accept()
    override suspend fun discover(): List<TransportObservation> = discovery.discover()
    override suspend fun release() {
        val operation = synchronized(gate) {
            stopping ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        supervisorScope {
                            // Begin both: a pending NSD callback must not prevent socket teardown from starting.
                            val operations = listOf(async { discovery.close() }, async { transport.release() })
                            val failures = mutableListOf<Exception>()
                            operations.forEach { try { it.await() } catch (error: Exception) { failures.add(error) } }
                            if (failures.isNotEmpty()) throw IllegalStateException("Android LAN cleanup did not converge", failures.first())
                                .also { error -> failures.drop(1).forEach(error::addSuppressed) }
                        }
                    } finally { root.complete() }
                }.also { stopping = it }
            }
        }
        operation.start(); operation.await()
    }
}
