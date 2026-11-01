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
    private class Protocol : IProtocolControl {
        var missing = false; var wrongBinding = false; var authority = true; var lease: Lease? = null; var opening: CompletableDeferred<Unit>? = null
        override fun getSnapshot() = ProtocolAvailability("test-only", "test-only", "test-only", emptyList())
        override fun isCurrentAuthenticated(binding: ProtocolSessionBinding) = authority && lease?.getSnapshot()?.let { it.binding == binding && it.phase == ProtocolSessionPhase.Authenticated } == true
        override suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease {
            if (missing) throw ProtocolCapabilityUnavailableException("TEST_MISSING")
            opening?.let { it.complete(Unit); awaitCancellation() }
            return Lease(if (wrongBinding) binding.copy(expectedPeer = PeerId.parse("wrong")) else binding, usage).also { lease = it }
        }
    }
    private class Lease(binding: ProtocolSessionBinding, private val usage: IProtocolConnectionUsage) : IProtocolSessionLease {
        @Volatile private var snapshot = ProtocolSessionSnapshot(binding, ProtocolSessionPhase.Authenticated, emptyList())
        private val events = Channel<ProtocolSessionSnapshot>(Channel.UNLIMITED)
        var closes = 0; var failClose = false
        override fun getSnapshot() = snapshot
        override fun watch(): Flow<ProtocolSessionSnapshot> = events.receiveAsFlow()
        fun revoke() { snapshot = ProtocolSessionSnapshot(snapshot.binding, ProtocolSessionPhase.Revoked, emptyList()); events.trySend(snapshot) }
        override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
            direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease = error("Lifecycle fixture only")
        override suspend fun close() { closes++; if (failClose) throw java.io.IOException("Synthetic protocol close failure");
            snapshot = ProtocolSessionSnapshot(snapshot.binding, ProtocolSessionPhase.Closed, emptyList()); events.close(); usage.release() }
    }
    private class Wire : ITransportConnection {
        override val id = ConnectionId.new()
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("test.wan"), TransportDeliveryMode.ByteStream, 4096)
        override var state = TransportConnectionState.Connected; var closes = 0
        override suspend fun send(payload: ByteArray): TransportSendReceipt = error("Lifecycle fixture")
        override fun receive(): Flow<ByteArray> = emptyFlow()
        override suspend fun close() { closes++; state = TransportConnectionState.Closed }
    }
}
