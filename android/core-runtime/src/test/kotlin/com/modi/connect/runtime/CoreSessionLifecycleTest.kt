package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.SessionDirectoryPlugin
import com.modi.connect.sessions.ConnectionLeasePool
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import org.junit.Assert.*
import org.junit.Test

class CoreSessionLifecycleTest {
    private class Product(val protocol: ProtocolSessionOwnerTest.Protocol) {
        val sessions = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(sessions)
        val plugin = SessionDirectoryPlugin(sessions, pool, protocol, { PluginInstanceId.new() }, { })
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { plugin })))
    }
    @Test fun `core authenticated callback exposes negotiated profile and revocation drains its child`() = runBlocking { withTimeout(5000) {
        val protocol = ProtocolSessionOwnerTest.Protocol().also { it.companions = true }; val registry = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(registry)
        var child: IChildResourceScope? = null; var work: IOwnedWork? = null; val received = CompletableDeferred<Unit>()
        val plugin = SessionDirectoryPlugin(registry, pool, protocol, { PluginInstanceId.new() },
            { child?.release(); Unit }, { owner, resources ->
                val profile = checkNotNull(owner.getCompanionSession()); val own = resources.createChild(); child = own
                work = own.resources.launch { profile.receiveEvents().collect { require(it.binding == owner.getSnapshot().binding); received.complete(Unit) } }
            })
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { plugin }))); host.initialize()
        val session = plugin.openRegisteredConnection(pool.register(PeerId.parse("remote"), ProtocolSessionOwnerTest.Wire()), PeerId.parse("remote"))
        val binding = session.getSnapshot().binding
        protocol.lease!!.companionEvents.send(ProtocolCompanionDecision(binding, java.util.UUID.randomUUID(), PluginCompanionPhase.AwaitingConsent)); received.await()
        session.close(); assertTrue(runCatching { work!!.awaitCompletion() }.exceptionOrNull() is CancellationException); host.shutdown(); assertEquals(1, protocol.lease!!.closes)
    } }
    @Test fun `actual protected core plugin owns two devices and reaps only the closed one`() = runBlocking { withTimeout(5000) {
        val p = Product(ProtocolSessionOwnerTest.Protocol()); p.host.initialize()
        val a = ProtocolSessionOwnerTest.Wire(); val b = ProtocolSessionOwnerTest.Wire()
        val registeredA = p.pool.register(PeerId.parse("a"), a)
        val one = p.plugin.openRegisteredConnection(registeredA, PeerId.parse("a"))
        val two = p.plugin.openRegisteredConnection(p.pool.register(PeerId.parse("b"), b), PeerId.parse("b"))
        assertEquals(2, p.plugin.getProtocolSessions().size); one.close(); p.plugin.reapClosedSessions()
        assertEquals(1, p.plugin.getProtocolSessions().size); assertEquals(0, b.closes); assertEquals(1, a.closes)
        assertEquals(ProtocolSessionPhase.Authenticated, two.getSnapshot().phase)
        p.host.shutdown(); assertEquals(1, b.closes); assertTrue(p.sessions.getSnapshot().sessions.isEmpty())
        assertTrue(runCatching { p.plugin.openRegisteredConnection(registeredA, PeerId.parse("a")) }.exceptionOrNull() is ServiceAccessException)
    } }
    @Test fun `repeated core sessions do not exhaust plugin root budget`() = runBlocking { withTimeout(10000) {
        val p = Product(ProtocolSessionOwnerTest.Protocol()); p.host.initialize(); val peer = PeerId.parse("remote")
        repeat(300) {
            val session = p.plugin.openRegisteredConnection(p.pool.register(peer, ProtocolSessionOwnerTest.Wire()), peer)
            session.close(); p.plugin.reapClosedSessions()
        }
        assertTrue(p.plugin.getProtocolSessions().isEmpty()); assertTrue(p.sessions.getSnapshot().sessions.isEmpty()); assertTrue(p.host.coreBootstrapSucceeded); p.host.shutdown()
    } }
    @Test fun `core shutdown cancels pending authentication and closes the other device`() = runBlocking { withTimeout(5000) {
        val protocol = ProtocolSessionOwnerTest.Protocol(); val p = Product(protocol); p.host.initialize()
        val a = ProtocolSessionOwnerTest.Wire(); val b = ProtocolSessionOwnerTest.Wire()
        p.plugin.openRegisteredConnection(p.pool.register(PeerId.parse("a"), a), PeerId.parse("a"))
        protocol.opening = CompletableDeferred()
        val pending = async { p.plugin.openRegisteredConnection(p.pool.register(PeerId.parse("b"), b), PeerId.parse("b")) }
        protocol.opening!!.await(); val stopping = async { p.host.shutdown() }
        assertTrue(runCatching { pending.await() }.exceptionOrNull() is CancellationException); stopping.await()
        assertEquals(1, a.closes); assertEquals(1, b.closes); assertTrue(p.sessions.getSnapshot().sessions.isEmpty())
    } }
    @Test fun `failed cleanup stays visible and does not skip another device shutdown`() = runBlocking { withTimeout(5000) {
        val protocol = ProtocolSessionOwnerTest.Protocol(); val p = Product(protocol); p.host.initialize()
        val a = ProtocolSessionOwnerTest.Wire(); val b = ProtocolSessionOwnerTest.Wire()
        val first = p.plugin.openRegisteredConnection(p.pool.register(PeerId.parse("a"), a), PeerId.parse("a")); val aLease = protocol.lease!!
        val second = p.plugin.openRegisteredConnection(p.pool.register(PeerId.parse("b"), b), PeerId.parse("b"))
        aLease.failClose = true; assertTrue(runCatching { first.close() }.isFailure); assertTrue(runCatching { p.plugin.reapClosedSessions() }.isFailure)
        assertEquals(ProtocolSessionPhase.Authenticated, second.getSnapshot().phase); assertEquals(0, b.closes)
        assertTrue(p.plugin.getProtocolSessions().any { it.binding.expectedPeer == PeerId.parse("a") && it.phase == ProtocolSessionPhase.Failed })
        assertTrue(runCatching { p.host.shutdown() }.isFailure); assertEquals(1, b.closes)
    } }
}
