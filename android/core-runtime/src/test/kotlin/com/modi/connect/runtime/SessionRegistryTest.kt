package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.sessions.SessionRegistry
import org.junit.Assert.*
import org.junit.Test

class SessionRegistryTest {
    @Test fun `replacing connections does not accumulate historical connection keys`() {
        val session = SessionRegistry(PeerId.parse("local")).open(PeerId.parse("remote"), PluginInstanceId.new())
        repeat(1024) {
            val binding = session.bindConnection(PeerId.parse("remote"), ConnectionId.new(), TransportProviderId.parse("transport.lan"))
            session.unbindConnection(binding)
        }
        assertTrue(session.getSnapshot().connections.isEmpty())
    }
    private val local = PeerId.parse("local")
    private val remote = PeerId.parse("remote")
    @Test fun `two party session rejects third peer and never claims wire Ready`() {
        val registry = SessionRegistry(local); val session = registry.open(remote, PluginInstanceId.new())
        val connection = ConnectionId.new(); val provider = TransportProviderId.parse("community.wan")
        assertThrows(IllegalStateException::class.java) { session.bindConnection(PeerId.parse("third"), connection, provider) }
        session.bindConnection(remote, connection, provider)
        assertEquals(PeerSessionPhase.TransportBound, session.getSnapshot().phase)
        assertFalse(PeerSessionPhase.entries.any { it.name == "Ready" })
    }
    @Test fun `same role businesses and multiple peers do not collide`() {
        val registry = SessionRegistry(local); val owner = PluginInstanceId.new(); val first = registry.open(remote, owner)
        val second = registry.open(PeerId.parse("other"), owner); val channel = ChannelId.parse("audio/primary")
        val one = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(remote), ExecutionGeneration.from(1))
        val two = one.copy(id = BusinessInstanceId.new()); first.attachBusiness(owner, one, channel); first.attachBusiness(owner, two, channel)
        first.detachBusiness(owner, one.id, one.generation, channel)
        assertEquals(1, first.getSnapshot().businesses.size); assertTrue(second.getSnapshot().businesses.isEmpty())
        assertEquals(2, registry.getSnapshot().sessions.size)
    }
    @Test fun `old generation cannot detach replacement and local work has no peer session`() {
        val registry = SessionRegistry(local); val owner = PluginInstanceId.new(); val session = registry.open(remote, owner)
        val channel = ChannelId.parse("data/primary")
        val one = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(remote), ExecutionGeneration.from(1))
        session.attachBusiness(owner, one, channel); session.detachBusiness(owner, one.id, one.generation, channel)
        val next = one.copy(generation = one.generation.next()); session.attachBusiness(owner, next, channel)
        assertThrows(IllegalStateException::class.java) { session.detachBusiness(owner, one.id, one.generation, channel) }
        assertThrows(IllegalStateException::class.java) { session.attachBusiness(owner, one.copy(id = BusinessInstanceId.new(), scope = BusinessScope.Local), channel) }
        assertEquals(next.generation, session.getSnapshot().businesses.single().generation)
    }
    @Test fun `released generation cannot reattach through late callback`() {
        val session = SessionRegistry(local).open(remote, PluginInstanceId.new()); val owner = PluginInstanceId.new()
        val channel = ChannelId.parse("audio/primary"); val request = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(remote), ExecutionGeneration.from(1))
        session.attachBusiness(owner, request, channel); session.detachBusiness(owner, request.id, request.generation, channel)
        assertThrows(IllegalStateException::class.java) { session.attachBusiness(owner, request, channel) }
    }
    @Test fun `closing requires converged bindings and close is idempotent`() {
        val registry = SessionRegistry(local); val session = registry.open(remote, PluginInstanceId.new())
        val binding = session.bindConnection(remote, ConnectionId.new(), TransportProviderId.parse("transport.lan"))
        session.requestClose(); assertThrows(IllegalStateException::class.java) { session.completeClose() }
        assertEquals(PeerSessionPhase.Closing, session.getSnapshot().phase)
        assertThrows(IllegalStateException::class.java) { session.bindConnection(remote, ConnectionId.new(), TransportProviderId.parse("transport.lan")) }
        session.unbindConnection(binding); session.completeClose(); session.completeClose()
        assertEquals(PeerSessionPhase.Closed, session.getSnapshot().phase); assertTrue(registry.getSnapshot().sessions.isEmpty())
    }
    @Test fun `old connection binding cannot remove new usage of same physical connection`() {
        val session = SessionRegistry(local).open(remote, PluginInstanceId.new()); val id = ConnectionId.new(); val provider = TransportProviderId.parse("transport.lan")
        val first = session.bindConnection(remote, id, provider); session.unbindConnection(first)
        val second = session.bindConnection(remote, id, provider)
        assertThrows(IllegalStateException::class.java) { session.unbindConnection(first) }
        assertEquals(1, session.getSnapshot().connections.size); session.unbindConnection(second)
    }
}
