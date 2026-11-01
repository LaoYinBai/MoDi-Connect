package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.TransportRuntime
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test

class TransportRuntimeTest {
    private val provider = TransportProviderId.parse("community.wan")
    private fun manifest(id: String = "community.transport-test", dependencies: List<PackageDependency> = emptyList()) =
        PluginManifest(PluginId.parse(id), "test", "0.1.0", "*", roles = listOf(PluginRole.Transport), packageDependencies = dependencies)
    private fun request() = TransportConnectRequest(PeerId.parse("remote"), TransportEndpoint.parse("opaque:remote"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))
    @Test fun `dynamic generic provider discovers without connecting and owns returned connections through shutdown`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val probe = Probe(); val manifest = manifest()
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        host.initialize(); assertEquals(provider, hub.getProviders().single().id); assertEquals(0, probe.connects)
        assertEquals(1, hub.discover(provider).size); assertEquals(0, probe.connects)
        val connection = hub.connect(provider, request()); assertEquals(1, probe.connects); host.shutdown(); assertEquals(1, probe.wire.closes)
        assertTrue(runCatching { hub.connect(provider, request()) }.isFailure); assertTrue(runCatching { connection.send(byteArrayOf(1)) }.isFailure)
    } }
    @Test fun `duplicate provider cannot replace live native role`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val first = Probe(); val second = Probe(); val manifest = manifest()
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { first }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        val other = manifest("community.second-provider", listOf(PackageDependency(manifest.id, "*")))
        host.registerExternal(HostPluginDefinition(other, { second }, attachNative = { plugin, context -> hub.attach(other, plugin, context) }))
        host.initialize(); assertTrue(runCatching { host.activateExternal(other.id) }.isFailure)
        assertEquals(1, hub.getProviders().size); hub.connect(provider, request()); assertEquals(1, first.connects); assertEquals(0, second.connects); host.shutdown()
    } }
    @Test fun `duplicate physical return grants no authority to close existing connection`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val probe = Probe(); val manifest = manifest()
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        host.initialize(); val first = hub.connect(provider, request()); assertTrue(runCatching { hub.connect(provider, request()) }.isFailure)
        assertEquals(0, probe.wire.closes); first.close(); assertEquals(1, probe.wire.closes); host.shutdown()
    } }
    @Test fun `shutdown closes late owned return even when factory ignored cancellation`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val probe = Probe(); val manifest = manifest()
        val entered = CompletableDeferred<Unit>(); val cancelled = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        probe.beforeReturn = {
            entered.complete(Unit)
            try { awaitCancellation() } catch (_: CancellationException) {
                cancelled.complete(Unit)
                kotlin.coroutines.suspendCoroutine<Unit> { continuation -> finish.invokeOnCompletion { continuation.resumeWith(Result.success(Unit)) } }
            }
        }
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        host.initialize(); val connecting = async { runCatching { hub.connect(provider, request()) } }; entered.await(); val stopping = async { host.shutdown() }
        cancelled.await(); finish.complete(Unit); assertTrue(connecting.await().isFailure); stopping.await(); assertEquals(1, probe.wire.closes)
    } }
    @Test fun `ending listener keeps transferred connection until provider shutdown`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val probe = Probe(); val manifest = manifest()
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        host.initialize(); val accepted = hub.accept(provider).first()
        assertEquals(0, probe.connects); assertEquals(0, probe.wire.closes); accepted.send(byteArrayOf(1))
        host.shutdown(); assertEquals(1, probe.wire.closes)
    } }
    @Test fun `ending listener closes unclaimed buffered connection only`() = runBlocking { withTimeout(5000) {
        lateinit var host: PluginRuntimeHost; val hub = TransportRuntime { host.isCurrentPlugin(it) }; val probe = Probe().also { it.extra = Connection() }; val manifest = manifest()
        host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub })))
        host.registerExternal(HostPluginDefinition(manifest, { probe }, attachNative = { plugin, context -> hub.attach(manifest, plugin, context) }), true)
        host.initialize(); val collector = launch { hub.accept(provider).collect { probe.buffered.await(); cancel() } }; collector.join()
        assertEquals(0, probe.wire.closes); assertEquals(1, probe.extra!!.closes)
        host.shutdown(); assertEquals(1, probe.wire.closes); assertEquals(1, probe.extra!!.closes)
    } }
    private inner class Probe : IPlugin, ITransport, ITransportConnector, ITransportDiscovery, ITransportListener {
        override val descriptor = TransportProviderDescriptor(provider, TransportDeliveryMode.ByteStream, 4096)
        val wire = Connection(); var extra: Connection? = null; val buffered = CompletableDeferred<Unit>(); var connects = 0; var beforeReturn: (suspend () -> Unit)? = null
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override suspend fun discover() = listOf(TransportObservation(TransportEndpoint.parse("opaque:remote"), "candidate"))
        override fun accept(): Flow<ITransportConnection> = flow { emit(wire); extra?.let { emit(it); buffered.complete(Unit) }; awaitCancellation() }
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection { connects++; beforeReturn?.invoke(); return wire }
    }
    private inner class Connection : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(provider, TransportDeliveryMode.ByteStream, 4096)
        override var state = TransportConnectionState.Connected; var closes = 0
        override suspend fun send(payload: ByteArray) = TransportSendReceipt(payload.size)
        override fun receive(): Flow<ByteArray> = emptyFlow()
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
    }
}
