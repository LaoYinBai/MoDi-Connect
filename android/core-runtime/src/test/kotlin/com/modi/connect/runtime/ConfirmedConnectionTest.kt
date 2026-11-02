package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class ConfirmedConnectionTest {
    @Test fun `only live owner exact target connects and expired or foreign target never dispatches`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize()
        assertTrue(runCatching { f.control.connect(f.caller, UUID.randomUUID()) }.isFailure)
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.connect(PluginInstanceId.new(), target) }.isFailure); assertEquals(0, f.probe.connects)
        val session = f.control.connect(f.caller, target); assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase); assertEquals(1, f.probe.connects)
        f.source.close(); assertTrue(runCatching { f.control.connect(f.caller, target) }.isFailure); assertEquals(1, f.probe.connects)
        f.host.shutdown(); assertEquals(1, f.probe.wire.closes)
    } }
    @Test fun `missing protocol rejects before active transport calls`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); f.protocol.available = false
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.probe.connects); assertTrue(f.sessionControl.getProtocolSessions().isEmpty()); f.host.shutdown()
    } }
    @Test fun `revoked target after physical return closes new wire without authenticating`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        f.probe.beforeReturn = { f.source.close() }
        assertTrue(runCatching { f.control.connect(f.caller, target) }.isFailure)
        assertEquals(1, f.probe.wire.closes); assertTrue(f.sessionControl.getProtocolSessions().isEmpty()); f.host.shutdown()
    } }
    @Test fun `shutdown cancels pending confirmed dispatch`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val entered = CompletableDeferred<Unit>()
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        f.probe.beforeReturn = { entered.complete(Unit); awaitCancellation() }
        val connecting = async { runCatching { f.control.connect(f.caller, target) } }; entered.await(); f.host.shutdown()
        assertTrue(connecting.await().isFailure); assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
    } }
    @Test fun `invitation consumer never connects and only releases issuer scope`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize()
        assertTrue(runCatching { f.control.readInvitation(f.caller, "opaque") }.exceptionOrNull() is ProtocolCapabilityUnavailableException); assertEquals(0, f.protocol.reads)
        f.protocol.invitations = true; val parsed = f.control.readInvitation(f.caller, "opaque"); assertEquals("remote", parsed.expectedPeer.value)
        val invitation = f.control.createInvitation(f.caller, PeerId.parse("local"), parsed.endpoints)
        assertEquals("opaque", invitation.document.presentation); assertEquals(0, f.protocol.issuerReleases); invitation.release()
        assertEquals(1, f.protocol.issuerReleases)
        val confirmed = f.control.confirmInvitation(f.caller, "opaque", parsed.endpoints.single())
        assertTrue(f.directory.getSnapshot().targets.any { it.confirmationId == confirmed && it.ownerId == f.caller && it.expectedPeer == parsed.expectedPeer })
        assertEquals(0, f.probe.connects); assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
        f.protocol.expired = true; assertTrue(runCatching { f.control.readInvitation(f.caller, "opaque") }.isFailure); f.host.shutdown()
    } }
    @Test fun `incompatible protocol feature contract cannot parse or connect`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); f.protocol.invitations = true; f.protocol.contractVersion = "2.0.0"
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.readInvitation(f.caller, "opaque") }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertTrue(runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.protocol.reads); assertEquals(0, f.probe.connects); f.host.shutdown()
    } }
    @Test fun `invitation capability gate precedes local Group or listener preparation`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val provider = f.probe.descriptor.id
        assertTrue(runCatching { f.control.prepareInvitation(f.caller, PeerId.parse("local"), listOf(provider)) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.probe.preparations); f.protocol.invitations = true
        val invitation = f.control.prepareInvitation(f.caller, PeerId.parse("local"), listOf(provider)); assertEquals("opaque", invitation.document.presentation); invitation.release()
        assertEquals(1, f.probe.preparations); assertEquals(0, f.probe.connects); f.host.shutdown()
    } }
    private class Fixture {
        val directory = PeerDirectory(); val caller = PluginInstanceId.new(); val protocol = Protocol(); val probe = Probe()
        lateinit var host: PluginRuntimeHost
        private val registry = SessionRegistry(PeerId.parse("local")); private val pool = ConnectionLeasePool(registry)
        private val hub = TransportRuntime { host.isCurrentPlugin(it) }
        val sessionControl = SessionDirectoryPlugin(registry, pool, protocol, { PluginInstanceId.new() })
        val control = ConfirmedConnectionDispatcher(directory, hub, pool, sessionControl, protocol, confirmInvitation = directory::confirmInvitationTarget) { it == caller }
        val source = directory.openSource(probe.descriptor.id)
        init {
            val manifest = PluginManifest(PluginId.parse("test.transport"), "test", "0.1.0", "*", roles = listOf(PluginRole.Transport))
            host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub }), HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessionControl }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { control }), HostPluginDefinition(manifest, { probe }, attachNative = { p, c -> hub.attach(manifest, p, c) })))
            source.observe("remote", 1, TransportEndpoint.parse("opaque:target"), "not trusted", PeerId.parse("remote"))
        }
    }
    private class Protocol(private val inner: ProtocolSessionOwnerTest.Protocol = ProtocolSessionOwnerTest.Protocol()) : IProtocolControl by inner, IProtocolPairingControl {
        var contractVersion = "0.1.0"; var available = true; var invitations = false; var expired = false; var reads = 0; var issuerReleases = 0
        override fun getSnapshot() = ProtocolAvailability("test", "test", "test", if (available) listOf(ProvidedService(CapabilityId.parse("protocol.sessions"), contractVersion)) + (if (invitations) listOf(ProvidedService(CapabilityId.parse("protocol.invitations"), contractVersion)) else emptyList()) else emptyList())
        override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget {
            reads++; return ProtocolInvitationTarget(PeerId.parse("remote"), listOf(ProtocolInvitationEndpoint(TransportProviderId.parse("test.wan"), TransportEndpoint.parse("opaque:target"))), java.time.Instant.now().plusSeconds(if (expired) -60 else 60))
        }
        override suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: java.time.Instant, resources: IResourceScope): ProtocolInvitationDocument {
            resources.defer { issuerReleases++ }; return ProtocolInvitationDocument("opaque", expiresAt)
        }
    }
    private class Probe : IPlugin, ITransport, ITransportConnector, ITransportPreparation {
        val wire = ProtocolSessionOwnerTest.Wire(); var connects = 0; var preparations = 0; var beforeReturn: (suspend () -> Unit)? = null
        override val descriptor get() = wire.descriptor
        override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> { preparations++; return listOf(TransportEndpoint.parse("opaque:target")) }
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection { connects++; beforeReturn?.invoke(); return wire }
    }
}
