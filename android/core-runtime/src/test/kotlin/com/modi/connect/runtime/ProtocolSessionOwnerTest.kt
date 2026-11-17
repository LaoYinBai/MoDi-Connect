package com.modi.connect.runtime

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.ProtocolSessionOwner
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Test

class ProtocolSessionOwnerTest {
    @Test fun `open authenticates exact binding and close drains before removing topology`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions); val scope = OwnedResourceScope()
        val wire = Wire(); val protocol = Protocol(); var revoked = 0
        val owner = ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"),
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { revoked++ })
        assertEquals(ProtocolSessionPhase.Authenticated, owner.getSnapshot().phase); assertEquals(1, sessions.getSnapshot().sessions.size)
        owner.close(); scope.stop(); assertTrue(sessions.getSnapshot().sessions.isEmpty())
        assertEquals(1, revoked); assertEquals(1, protocol.lease!!.closes); assertEquals(1, wire.closes)
    } }
    @Test fun `mismatched or missing protocol never publishes authenticated session and cleans own connection`() = runBlocking { withTimeout(5000) {
        for (wrong in listOf(false, true)) {
            val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions); val scope = OwnedResourceScope()
            val wire = Wire(); val protocol = Protocol().apply { missing = !wrong; wrongBinding = wrong }
            assertTrue(runCatching { ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"),
                PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { }) }.isFailure)
            scope.stop(); assertTrue(sessions.getSnapshot().sessions.isEmpty()); assertEquals(1, wire.closes)
        }
    } }
    @Test fun `revocation observer cleans only its session`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val wa = Wire(); val wb = Wire(); val pa = Protocol(); val pb = Protocol(); val revoked = CompletableDeferred<Unit>()
        val one = ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("a"), wa), PeerId.parse("a"), PluginInstanceId.new(), PluginInstanceId.new(), pa, a, { revoked.complete(Unit) })
        val two = ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("b"), wb), PeerId.parse("b"), PluginInstanceId.new(), PluginInstanceId.new(), pb, b, { })
        pa.lease!!.revoke(); revoked.await(); one.close(); assertEquals(0, wb.closes)
        assertEquals(ProtocolSessionPhase.Authenticated, two.getSnapshot().phase); a.stop(); b.stop()
    } }
    @Test fun `cancellation during authentication waits cleanup and leaks no topology`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions); val scope = OwnedResourceScope()
        val wire = Wire(); val protocol = Protocol().apply { opening = CompletableDeferred() }
        val start = async { ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"),
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { }) }
        protocol.opening!!.await(); start.cancel(); start.join(); scope.stop()
        assertTrue(sessions.getSnapshot().sessions.isEmpty()); assertEquals(1, wire.closes)
    } }
    @Test fun `failed close retained and cached snapshot cannot override live authority`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions); val scope = OwnedResourceScope(); val protocol = Protocol()
        val owner = ProtocolSessionOwner.open(sessions, pool.register(PeerId.parse("remote"), Wire()), PeerId.parse("remote"),
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { })
        protocol.authority = false; assertEquals(ProtocolSessionPhase.Revoked, owner.getSnapshot().phase)
        protocol.lease!!.failClose = true; assertTrue(runCatching { owner.close() }.isFailure)
        assertEquals(ProtocolSessionPhase.Failed, owner.getSnapshot().phase)
        assertEquals(PluginFailureCode.CleanupIncomplete, owner.getSnapshot().failure!!.code)
        assertEquals(1, sessions.getSnapshot().sessions.size); assertTrue(runCatching { scope.stop() }.isFailure)
    } }
    @Test fun `local contracts publish initially and withdrawal updates same Session`() = runBlocking { withTimeout(5000) {
        val registry = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(registry); val protocol = Protocol(); val scope = OwnedResourceScope(); val wire = Wire()
        val owner = ProtocolSessionOwner.open(registry, pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"), PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { })
        val capabilities = java.util.concurrent.atomic.AtomicReference(listOf(ProvidedService(CapabilityId.parse("business.test"), "0.1.0")))
        owner.publishLocalCapabilities(capabilities::get, scope)
        assertEquals("0.1.0", protocol.lease!!.publications.receive().single().contractVersion)
        capabilities.set(emptyList()); assertTrue(protocol.lease!!.publications.receive().isEmpty())
        owner.close(); scope.stop(); assertEquals(1, wire.closes)
    } }
    @Test fun `Session stop joins pending initial publication`() = runBlocking { withTimeout(5000) {
        val registry = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(registry); val protocol = Protocol(); val scope = OwnedResourceScope()
        val owner = ProtocolSessionOwner.open(registry, pool.register(PeerId.parse("remote"), Wire()), PeerId.parse("remote"), PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { })
        protocol.lease!!.publicationEntered = CompletableDeferred()
        val publishing = async { runCatching { owner.publishLocalCapabilities({ emptyList() }, scope) } }
        protocol.lease!!.publicationEntered!!.await(); owner.close()
        assertTrue(publishing.await().isFailure); scope.stop(); assertTrue(registry.getSnapshot().sessions.isEmpty())
    } }
    @Test fun `closed physical usage cannot retain cached authenticated snapshot`() = runBlocking { withTimeout(5000) {
        val registry = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(registry); val protocol = Protocol(); val scope = OwnedResourceScope(); val wire = Wire()
        val owner = ProtocolSessionOwner.open(registry, pool.register(PeerId.parse("remote"), wire), PeerId.parse("remote"), PluginInstanceId.new(), PluginInstanceId.new(), protocol, scope, { })
        wire.close(); assertEquals(ProtocolSessionPhase.Revoked, owner.getSnapshot().phase); owner.close(); scope.stop()
    } }
    internal class Protocol : IProtocolControl {
        var authorizationMode: ProtocolAuthorizationMode? = ProtocolAuthorizationMode.LongTerm
        var companions = false; var missing = false; var wrongBinding = false; var authority = true; var lease: Lease? = null; var opening: CompletableDeferred<Unit>? = null
        private val sessions = java.util.concurrent.ConcurrentHashMap<ProtocolSessionBinding, Lease>()
        override fun getSnapshot() = ProtocolAvailability("test-only", "test-only", "test-only", emptyList())
        override fun isCurrentAuthenticated(binding: ProtocolSessionBinding) = authority && sessions[binding]?.getSnapshot()?.let { it.binding == binding && it.phase == ProtocolSessionPhase.Authenticated } == true
        override suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease {
            if (missing) throw ProtocolCapabilityUnavailableException("TEST_MISSING")
            opening?.let { it.complete(Unit); awaitCancellation() }
            return Lease(if (wrongBinding) binding.copy(expectedPeer = PeerId.parse("wrong")) else binding, usage, companions, authorizationMode).also { lease = it; sessions[binding] = it }
        }
    }
    internal class Lease(override val binding: ProtocolSessionBinding, private val usage: IProtocolConnectionUsage, companions: Boolean = false,
        private val mode: ProtocolAuthorizationMode? = null) : IProtocolSessionLease, IProtocolCompanionSession, IProtocolLocalCapabilities, IProtocolAuthorizationStatus {
        override fun getCurrentAuthorizationMode(binding: ProtocolSessionBinding) = mode.takeIf { binding == this.binding }
        @Volatile private var snapshot = ProtocolSessionSnapshot(binding, ProtocolSessionPhase.Authenticated, if (companions) listOf(ProvidedService(CapabilityId.parse("plugin.install-coordination"), "0.1.0")) else emptyList())
        private val events = Channel<ProtocolSessionSnapshot>(Channel.UNLIMITED)
        val companionEvents = Channel<ProtocolCompanionEvent>(Channel.UNLIMITED)
        val companionDecisions = Channel<ProtocolCompanionDecision>(Channel.UNLIMITED)
        override fun receiveEvents() = companionEvents.receiveAsFlow()
        override suspend fun sendRequest(request: ProtocolCompanionRequest) { }
        override suspend fun sendDecision(decision: ProtocolCompanionDecision) { companionDecisions.send(decision) }
        val publications = Channel<List<ProvidedService>>(Channel.UNLIMITED)
        var publicationEntered: CompletableDeferred<Unit>? = null
        override suspend fun updateLocalCapabilities(capabilities: List<ProvidedService>) { publicationEntered?.let { it.complete(Unit); awaitCancellation() }; publications.send(capabilities.toList()) }
        var closes = 0; var failClose = false
        var wrongChannel = false; val channels = mutableListOf<TestChannel>()
        override fun getSnapshot() = snapshot
        override fun watch(): Flow<ProtocolSessionSnapshot> = events.receiveAsFlow()
        fun revoke() { snapshot = ProtocolSessionSnapshot(snapshot.binding, ProtocolSessionPhase.Revoked, emptyList()); events.trySend(snapshot) }
        override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
            direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease =
            TestChannel(if (wrongChannel) request.copy(id = BusinessInstanceId.new()) else request, binding.sessionId, channel).also { channels.add(it) }
        override suspend fun close() { closes++; if (failClose) throw java.io.IOException("Synthetic protocol close failure");
            snapshot = ProtocolSessionSnapshot(snapshot.binding, ProtocolSessionPhase.Closed, emptyList()); events.close(); usage.release() }
    }
    internal class TestChannel(private val request: BusinessInstanceRequest, override val sessionId: SessionId,
        override val channelId: ChannelId) : IChannelMessageLease {
        override val ownerId get() = request.id
        override val generation get() = request.generation
        var localProperties: ChannelProperties? = null
        override suspend fun updateLocalProperties(properties: ChannelProperties) { localProperties = properties }
        override fun watchPeerProperties(): Flow<ChannelProperties> = flow { emit(ChannelProperties(listOf(ChannelProperty("test.peer", "value")))); awaitCancellation() }
        var sends = 0; var releases = 0; var failRelease = false
        override suspend fun send(payload: ByteArray) { currentCoroutineContext().ensureActive(); sends++ }
        override fun receive(): Flow<ByteArray> = flowOf(byteArrayOf(42))
        override fun receiveMessages(): Flow<ChannelMessage> = flowOf(ChannelMessage(byteArrayOf(42), ChannelSequence.from(22uL, 16)))
        override suspend fun release() { releases++; if (failRelease) throw java.io.IOException("Synthetic channel release failure") }
    }
    internal class Wire : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.wan"), TransportDeliveryMode.ByteStream, 4096)
        override var state = TransportConnectionState.Connected; var closes = 0
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Lifecycle fixture")
        var waitForReader: CompletableDeferred<Unit>? = null
        var readerDrained: CompletableDeferred<Unit>? = null
        override fun receive(): Flow<ByteArray> = flow {
            waitForReader?.let {
                it.complete(Unit)
                try { awaitCancellation() } finally { readerDrained!!.complete(Unit) }
            }
        }
        override suspend fun close() {
            readerDrained?.let { assertTrue("Physical close raced provisional reader", it.isCompleted) }
            closes++; state = TransportConnectionState.Closed
        }
    }
}
