package com.modi.connect.runtime

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.ProtocolSessionOwner
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test

class ProtocolChannelBindingTest {
    private val peer = PeerId.parse("remote")
    private fun request() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
    @Test fun `audio stop keeps file alive on same authenticated connection and preserves real sequence`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val wire = ProtocolSessionOwnerTest.Wire(); val protocol = ProtocolSessionOwnerTest.Protocol()
        val root = OwnedResourceScope(); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, wire), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        val audio = session.openChannel(PluginInstanceId.new(), request(), ChannelId.parse("audio/primary"), CapabilityId.parse("test.audio"), ChannelFlowDirection.ReceiveOnly, a)
        val file = session.openChannel(PluginInstanceId.new(), request(), ChannelId.parse("file/primary"), CapabilityId.parse("test.file"), ChannelFlowDirection.Duplex, b)
        assertEquals(2, sessions.getSnapshot().sessions.single().businesses.size)
        assertTrue(runCatching { audio.send(byteArrayOf(1)) }.isFailure); assertEquals(0, protocol.lease!!.channels[0].sends)
        assertEquals(ChannelSequence.from(22uL, 16), (audio as IChannelMessageLease).receiveMessages().first().sequence)
        a.stop(); assertEquals(1, sessions.getSnapshot().sessions.single().businesses.size); assertEquals(0, wire.closes)
        file.send(byteArrayOf(2)); assertEquals(1, protocol.lease!!.channels[1].sends)
        assertTrue(runCatching { audio.send(byteArrayOf(1)) }.isFailure)
        b.stop(); assertTrue(sessions.getSnapshot().sessions.single().businesses.isEmpty()); assertEquals(0, wire.closes)
        root.stop(); assertEquals(1, wire.closes)
    } }
    @Test fun `wrong scope and foreign returned identity never grant or release a foreign handle`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val protocol = ProtocolSessionOwnerTest.Protocol(); val root = OwnedResourceScope(); val scope = OwnedResourceScope()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, ProtocolSessionOwnerTest.Wire()), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        val wrong = request().copy(scope = BusinessScope.forPeer(PeerId.parse("wrong")))
        assertTrue(runCatching { session.openChannel(PluginInstanceId.new(), wrong, ChannelId.parse("test/primary"), CapabilityId.parse("test.use"), ChannelFlowDirection.Duplex, scope) }.isFailure)
        assertTrue(protocol.lease!!.channels.isEmpty()); protocol.lease!!.wrongChannel = true
        assertTrue(runCatching { session.openChannel(PluginInstanceId.new(), request(), ChannelId.parse("test/primary"), CapabilityId.parse("test.use"), ChannelFlowDirection.Duplex, scope) }.isFailure)
        assertTrue(sessions.getSnapshot().sessions.single().businesses.isEmpty()); assertEquals(0, protocol.lease!!.channels.single().releases)
        scope.stop(); root.stop()
    } }
    @Test fun `live authority revocation blocks cached channel before underlying send`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val protocol = ProtocolSessionOwnerTest.Protocol(); val root = OwnedResourceScope(); val scope = OwnedResourceScope()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, ProtocolSessionOwnerTest.Wire()), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        val lane = session.openChannel(PluginInstanceId.new(), request(), ChannelId.parse("test/primary"), CapabilityId.parse("test.use"), ChannelFlowDirection.SendOnly, scope)
        protocol.authority = false; assertTrue(runCatching { lane.send(byteArrayOf(1)) }.isFailure); assertEquals(0, protocol.lease!!.channels[0].sends)
        scope.stop(); root.stop()
    } }
    @Test fun `failed channel stop retains binding and forbids false clean session close`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val protocol = ProtocolSessionOwnerTest.Protocol(); val root = OwnedResourceScope(); val scope = OwnedResourceScope()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, ProtocolSessionOwnerTest.Wire()), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        session.openChannel(PluginInstanceId.new(), request(), ChannelId.parse("test/primary"), CapabilityId.parse("test.use"), ChannelFlowDirection.Duplex, scope)
        protocol.lease!!.channels[0].failRelease = true; assertTrue(runCatching { scope.stop() }.isFailure)
        assertEquals(1, sessions.getSnapshot().sessions.single().businesses.size); assertTrue(runCatching { root.stop() }.isFailure)
        assertEquals(ProtocolSessionPhase.Failed, session.getSnapshot().phase)
    } }
    @Test fun `old generation release cannot remove replacement binding`() = runBlocking { withTimeout(5000) {
        val sessions = SessionRegistry(PeerId.parse("local")); val protocol = ProtocolSessionOwnerTest.Protocol(); val root = OwnedResourceScope(); val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, ProtocolSessionOwnerTest.Wire()), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        val owner = PluginInstanceId.new(); val request = request(); val channel = ChannelId.parse("test/primary"); val purpose = CapabilityId.parse("test.use")
        val prior = session.openChannel(owner, request, channel, purpose, ChannelFlowDirection.Duplex, a); a.stop()
        val replacement = request.copy(generation = request.generation.next())
        session.openChannel(owner, replacement, channel, purpose, ChannelFlowDirection.Duplex, b); prior.release()
        assertEquals(replacement.generation, sessions.getSnapshot().sessions.single().businesses.single().generation)
        b.stop(); root.stop()
    } }
}
