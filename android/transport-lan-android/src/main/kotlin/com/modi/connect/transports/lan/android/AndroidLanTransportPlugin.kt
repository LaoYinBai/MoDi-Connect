package com.modi.connect.transports.lan.android

import android.content.Context
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.lan.LanTransportPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow

/** Android composition only. Portable LAN sockets never import Android NSD or legacy application code. */
class AndroidLanTransportPlugin internal constructor(private val transport: LanTransportPlugin,
    private val discovery: AndroidLanDiscovery, private val registration: ILanNsdRegistrationOperations? = null,
    private val advertiseName: String? = null, private val nativeCleanupTimeoutMillis: Long = 10_000) :
    IPlugin, ITransport, ITransportConnector, ITransportListener, ITransportDiscovery {
    constructor(context: Context) : this(LanTransportPlugin(), AndroidLanDiscovery(context))
    constructor(context: Context, listenAddress: String, listenPort: Int) : this(LanTransportPlugin(listenAddress, listenPort), AndroidLanDiscovery(context))
    constructor(context: Context, listenAddress: String, listenPort: Int, serviceName: String) : this(LanTransportPlugin(listenAddress, listenPort),
        AndroidLanDiscovery(context), AndroidNsdOperations(context.applicationContext), serviceName)
    private val gate = Any()
    private var stopping: Deferred<Unit>? = null
    private var nativeWork: IOwnedWork? = null
    private var nativeFailure: String? = null
    val discoveryFailure get() = synchronized(gate) { nativeFailure }
    private var advertisement: AndroidLanAdvertisement? = null
    override val descriptor get() = transport.descriptor
    val listeningPort get() = transport.listeningPort
    val discoveryState get() = discovery.state
    val advertisementState get() = synchronized(gate) { advertisement?.state }
    val advertisedName get() = synchronized(gate) { advertisement?.registeredName }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        context.resources.defer { release() }
        transport.initialize(context)
        nativeWork = context.resources.launch {
            try {
                discovery.start()
                if (advertiseName != null) {
                    val owned = synchronized(gate) {
                        check(stopping == null) { "LAN provider stopping" }
                        AndroidLanAdvertisement(checkNotNull(registration), advertiseName, checkNotNull(listeningPort)).also { advertisement = it }
                    }
                    currentCoroutineContext().ensureActive(); owned.start()
                }
            } catch (error: CancellationException) { if (currentCoroutineContext().isActive) synchronized(gate) { nativeFailure = error.javaClass.simpleName } }
            catch (error: Exception) { synchronized(gate) { nativeFailure = error.javaClass.simpleName } }
        }
    }
    override suspend fun connect(request: TransportConnectRequest): ITransportConnection = transport.connect(request)
    override fun accept(): Flow<ITransportConnection> = transport.accept()
    override suspend fun discover(): List<TransportObservation> {
        checkNotNull(nativeWork) { "LAN provider is not initialized" }.awaitCompletion()
        check(discoveryState == LanDiscoveryState.Active) { "LAN discovery unavailable: $discoveryFailure" }
        return discovery.discover()
    }
    override suspend fun release() {
        val operation = synchronized(gate) {
            stopping ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        val native = nativeWork; native?.requestCancel()
                        supervisorScope {
                            // Begin socket teardown alongside NSD cleanup; drain discovery before unregistering
                            // self-advertisement so an in-flight local resolve is never starved of its record.
                            val owned = synchronized(gate) { advertisement }
                            val operations = listOf(
                                async {
                                    var failure: Exception? = null
                                    try { closeNative("discovery", discovery::close) } catch (error: Exception) { failure = error }
                                    if (owned != null) {
                                        try { closeNative("advertisement", owned::close) }
                                        catch (error: Exception) { if (failure == null) failure = error else failure.addSuppressed(error) }
                                    }
                                    if (failure != null) throw failure
                                },
                                async { transport.release() },
                            )
                            val failures = mutableListOf<Exception>()
                            operations.forEach { try { it.await() } catch (error: Exception) { failures.add(error) } }
                            try { native?.awaitCompletion() } catch (_: CancellationException) { /* Own worker cancellation is expected shutdown. */ } catch (error: Exception) { failures.add(error) }
                            if (failures.isNotEmpty()) throw IllegalStateException("Android LAN cleanup did not converge", failures.first())
                                .also { error -> failures.drop(1).forEach(error::addSuppressed) }
                        }
                    } finally { root.complete() }
                }.also { stopping = it }
            }
        }
        operation.start(); operation.await()
    }

    private suspend fun closeNative(operation: String, close: suspend () -> Unit) {
        // The NSD owner keeps its pending callback and can finish after this waiter times out.
        val closed = withTimeoutOrNull(nativeCleanupTimeoutMillis) { close(); true }
        check(closed == true) { "Android LAN $operation cleanup did not receive a terminal callback" }
    }
}
