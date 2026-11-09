package com.modi.connect.platform.runtime

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import com.modi.connect.sessions.SessionRegistry
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test

class ProductBusinessPluginTest {
    @Test fun `awaited Stop of an old request preserves the replacement and shared Session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val session = f.open()
        val old = f.client.prepare(session); f.client.startPrepared(old); f.client.stopPrepared(old)
        val next = f.client.prepare(session); f.client.startPrepared(next); f.client.stopPrepared(old)
        assertEquals(next, f.client.prepared); assertEquals(BusinessInstanceState.Running, f.client.snapshot!!.state); assertEquals(0, f.wire.closes)
        f.host.shutdown()
    } }

    @Test fun `capture consent and route are bound to exact prepared request and old results cannot revive it`() = runBlocking { withTimeout(5000) {
        lateinit var f: Fixture
        val capture = AndroidCaptureOwnerPlugin(null, client = { f.client })
        f = Fixture(intentPrepared = capture::register, extra = listOf(HostPluginDefinition(AndroidCaptureOwnerPlugin.declaration, { capture })))
        f.host.initialize(); val session = f.open(); val request = f.client.prepare(session)
        assertTrue(capture.needsProjection(request)); val permission = capture.createProjectionRequest(request)
        assertTrue(runCatching { capture.acceptProjection(request, permission, 0, null) }.isFailure)
        capture.selectRoute(2); assertTrue(capture.needsProjection(request)) // Existing intent keeps its snapshot.
        f.client.stop(); val replacement = f.client.prepare(session); assertFalse(capture.needsProjection(replacement))
        assertTrue(runCatching { capture.acceptProjection(request, permission, -1, null) }.isFailure)
        assertTrue(f.client.isCurrentPrepared(replacement)); assertEquals(0, f.probe.starts)
        f.client.stop(); f.host.shutdown()
    } }
    @Test fun `product single-active policy stops its own business and preserves Session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val session = f.open(); val request = f.client.prepare(session)
        assertTrue(runCatching { f.client.prepare(session) }.isFailure)
        f.client.startPrepared(request); assertEquals(BusinessInstanceState.Running, f.client.snapshot!!.state)
        f.client.stop(); assertNull(f.client.prepared); assertEquals(0, f.wire.closes); assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase)
        val replacement = f.client.prepare(session); assertNotEquals(request.id, replacement.id)
        assertTrue(runCatching { f.client.startPrepared(request) }.isFailure)
        f.client.stop(); f.host.shutdown(); assertEquals(1, f.wire.closes)
    } }
    @Test fun `Stop joins pending native preparation and cannot start retired business`() = runBlocking { withTimeout(5000) {
        val entered = CompletableDeferred<Unit>(); val f = Fixture(beforeStart = { _, _ -> entered.complete(Unit); awaitCancellation() })
        f.host.initialize(); val request = f.client.prepare(f.open())
        val opening = async { runCatching { f.client.startPrepared(request) } }; entered.await(); f.client.stop()
        assertTrue(opening.await().isFailure); assertEquals(0, f.probe.starts); assertNull(f.client.prepared); assertEquals(0, f.wire.closes)
        f.host.shutdown()
    } }
    @Test fun `Stop waits for late native result before completing and cannot revive old request`() = runBlocking { withTimeout(5000) {
        val entered = CompletableDeferred<Unit>(); val returned = CompletableDeferred<Unit>()
        val f = Fixture(beforeStart = { _, _ -> entered.complete(Unit); withContext(NonCancellable) { returned.await() } })
        f.host.initialize(); val request = f.client.prepare(f.open())
        val opening = async { runCatching { f.client.startPrepared(request) } }; entered.await()
        val stopping = async { f.client.stop() }; delay(50); assertFalse(stopping.isCompleted)
        returned.complete(Unit); stopping.await(); assertTrue(opening.await().isFailure); assertEquals(0, f.probe.starts)
        assertNull(f.client.failure); f.host.shutdown()
    } }
    @Test fun `public business broker uses exact authenticated Session and stopping one preserves the other`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val session = f.open(); val id = session.getSnapshot().binding.sessionId
        assertTrue(runCatching { f.manager.prepare(f.declaration.id, SessionId.parse("not-admitted")) }.exceptionOrNull() is ServiceAccessException)
        val a = f.manager.prepare(f.declaration.id, id); val b = f.manager.prepare(f.declaration.id, id)
        assertEquals(BusinessScope.forPeer(PeerId.parse("remote")), a.scope); assertFalse(f.closeIdle(id))
        f.manager.start(a); f.manager.start(b); f.manager.stop(a); assertFalse(f.closeIdle(id))
        assertTrue(f.manager.getSnapshots().any { it.id == b.id && it.state == BusinessInstanceState.Running })
        assertEquals(0, f.wire.closes); assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase)
        f.manager.stop(b); assertEquals(0, f.wire.closes); assertTrue(f.closeIdle(id)); assertTrue(f.closeIdle(id))
        assertTrue(runCatching { f.manager.prepare(f.declaration.id, id) }.exceptionOrNull() is ServiceAccessException)
        f.host.shutdown(); assertEquals(1, f.wire.closes)
    } }
    @Test fun `peer loss retires only its peer instance and keeps independent local work alive`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val session = f.open()
        val peer = f.manager.prepare(f.declaration.id, session.getSnapshot().binding.sessionId)
        val local = f.manager.prepare(f.declaration.id, null); f.manager.start(peer); f.manager.start(local)
        try {
            session.close()
            while (f.manager.getSnapshots().any { it.id == peer.id && it.state == BusinessInstanceState.Running }) delay(10)
            assertTrue(f.manager.getSnapshots().any { it.id == peer.id && it.state == BusinessInstanceState.Released })
            assertTrue(f.manager.getSnapshots().any { it.id == local.id && it.state == BusinessInstanceState.Running })
        } finally { f.host.shutdown() }
    } }
    private class Fixture(beforeStart: (suspend (BusinessInstanceRequest, IResourceScope) -> Unit)? = null,
        intentPrepared: ((BusinessInstanceRequest, IResourceScope) -> Unit)? = null, extra: List<HostPluginDefinition> = emptyList()) {
        val probe = Probe(); val wire = Wire()
        val declaration = PluginManifest(PluginId.parse("test.product-business"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business))
        private val registry = SessionRegistry(PeerId.parse("local")); private val pool = ConnectionLeasePool(registry)
        private val sessions = SessionDirectoryPlugin(registry, pool, Protocol(), { PluginInstanceId.new() })
        lateinit var host: PluginRuntimeHost
        private val channels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, { _, _, _ -> true })
        val manager = BusinessInstancesPlugin({ host }, sessions, channels, { false })
        val client = ProductBusinessPlugin({ host }, channels, declaration.id, beforeStart, intentPrepared)
        init { host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
            HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { channels }), HostPluginDefinition(declaration, { probe }),
            HostPluginDefinition(BusinessInstancesPlugin.declaration, { manager }),
            HostPluginDefinition(ProductBusinessPlugin.declaration(declaration.id, extra.map { it.manifest.id }), { client })) + extra) }
        suspend fun closeIdle(id: SessionId) = sessions.closeIdleSession(id)
        suspend fun open() = sessions.openRegisteredConnection(pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"))
    }
    private class Probe : IPlugin, IBusinessPlugin {
        var starts = 0
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            override val snapshot = context.request.let { BusinessInstanceSnapshot(it.id, it.scope, it.generation, BusinessInstanceState.Created) }
            override suspend fun start() { currentCoroutineContext().ensureActive(); starts++ }
            override suspend fun stop() { }
        }
    }
    // Controlled in-memory identity producer, never shipped in the application.
    private class Protocol : IProtocolControl {
        private var lease: Lease? = null
        override fun getSnapshot() = ProtocolAvailability("test", "test", "test", emptyList())
        override fun isCurrentAuthenticated(binding: ProtocolSessionBinding) = lease?.getSnapshot()?.let { it.binding == binding && it.phase == ProtocolSessionPhase.Authenticated } == true
        override suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease = Lease(binding, usage).also { lease = it }
        private class Lease(private val binding: ProtocolSessionBinding, private val usage: IProtocolConnectionUsage) : IProtocolSessionLease {
            private var closed = false
            override fun getSnapshot() = ProtocolSessionSnapshot(binding, if (closed) ProtocolSessionPhase.Closed else ProtocolSessionPhase.Authenticated, emptyList())
            override fun watch(): Flow<ProtocolSessionSnapshot> = flow { awaitCancellation() }
            override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease = error("No business I/O in this lifecycle fixture")
            override suspend fun close() { closed = true; usage.release() }
        }
    }
    private class Wire : ITransportConnection {
        override val id = ConnectionId.new(); override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.wan"), TransportDeliveryMode.ByteStream, 4096)
        override var state = TransportConnectionState.Connected; var closes = 0
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("No I/O")
        override fun receive(): Flow<ByteArray> = error("No I/O")
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
    }
}
