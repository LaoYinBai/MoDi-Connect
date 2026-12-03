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
    @Test fun `retained reconnect pins verified peer and endpoint and revocation blocks new calls`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize()
        val confirmation = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        val first = f.control.connect(f.caller, confirmation)
        assertTrue(runCatching { f.control.retainAuthenticatedTarget(f.caller, confirmation, first) }.exceptionOrNull() is ServiceAccessException)
        f.directory.rememberPeer(first.getSnapshot().binding.expectedPeer, null)
        f.source.close() // Authenticated Session, not current discovery, is the proof after consent delays.
        val retained = f.control.retainAuthenticatedTarget(f.caller, confirmation, first)
        first.close(); f.probe.wire = ProtocolSessionOwnerTest.Wire()
        f.control.connectRetained(f.caller, retained)
        assertEquals(ConnectionIntent.TrustedReconnect, f.probe.lastRequest!!.intent)
        assertEquals("remote", f.probe.lastRequest!!.expectedPeer!!.value)
        assertEquals("opaque:target", f.probe.lastRequest!!.endpoint.value)
        f.directory.revokePeer(PeerId.parse("remote"))
        assertTrue(runCatching { f.control.connectRetained(f.caller, retained) }.exceptionOrNull() is ServiceAccessException)
        assertEquals(2, f.probe.connects); f.host.shutdown()
    } }

    @Test fun `remembered peer cannot grant retained recovery to a temporary or unclassified Session`() = runBlocking { withTimeout(5000) {
        for (mode in listOf(null, ProtocolAuthorizationMode.Temporary)) {
            val f = Fixture(false); f.host.initialize(); f.protocol.setMode(mode)
            val confirmation = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
            val session = f.control.connect(f.caller, confirmation)
            f.directory.rememberPeer(session.getSnapshot().binding.expectedPeer, null)
            assertNull(session.getLongTermPeer())
            assertTrue(runCatching { f.control.retainAuthenticatedTarget(f.caller, confirmation, session) }.exceptionOrNull() is ServiceAccessException)
            assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase)
            f.host.shutdown()
        }
    } }

    @Test fun `explicit unknown peer authenticates before allocating real two-party Session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize()
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        val session = f.control.connect(f.caller, target)
        assertEquals("remote", session.getSnapshot().binding.expectedPeer.value); assertEquals(1, f.probe.connects)
        assertEquals(f.probe.lastRequest!!.generation, f.protocol.lastAdmission!!.attemptGeneration)
        f.host.shutdown()
    } }
    @Test fun `cancellation at final authority check closes the admitted session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false)
        f.host.initialize()
        val caller = SupervisorJob()
        f.protocol.afterOpen = { currentCoroutineContext().cancel() }
        try {
            val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
            val result = runCatching { withContext(caller) { f.control.connect(f.caller, target) } }
            assertTrue(result.exceptionOrNull() is CancellationException)
            assertEquals(1, f.probe.wire.closes)
            assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
        } finally {
            caller.cancel()
            f.host.shutdown()
        }
    } }

    @Test fun `claimed peer constrains admission and cannot skip the proof`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize()
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        f.protocol.admissionAvailable = false
        assertTrue(runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.probe.connects)

        f.protocol.admissionAvailable = true
        f.protocol.admittedPeer = PeerId.parse("another")
        assertTrue(runCatching { f.control.connect(f.caller, target) }.isFailure)
        assertEquals(PeerId.parse("remote"), f.protocol.lastAdmission?.expectedPeer)
        assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
        f.host.shutdown()
    } }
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
    @Test fun `artifact load failure is reported before any transport effect`() = runBlocking { withTimeout(5000) {
        val f = Fixture()
        f.host.initialize()
        f.protocol.failure = PluginFailure(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED")
        try {
            val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
            val connect = runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() as ProtocolCapabilityUnavailableException
            val listen = runCatching { f.control.listen(f.caller, f.probe.descriptor.id) { } }.exceptionOrNull() as ProtocolCapabilityUnavailableException
            val invite = runCatching { f.control.readInvitation(f.caller, "opaque") }.exceptionOrNull() as ProtocolCapabilityUnavailableException
            assertEquals(f.protocol.failure?.diagnostic, connect.code)
            assertEquals(connect.code, listen.code)
            assertEquals(connect.code, invite.code)
            assertEquals(0, f.probe.connects + f.probe.listens + f.protocol.reads)
            assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
        } finally { f.host.shutdown() }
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
        f.protocol.invitations = true
        for (invalid in listOf("a".repeat(65_537), "中".repeat(21_846), "\uD800")) {
            assertTrue(runCatching { f.control.readInvitation(f.caller, invalid) }.exceptionOrNull() is IllegalArgumentException)
        }
        assertEquals(0, f.protocol.reads)
        val parsed = f.control.readInvitation(f.caller, "opaque"); assertEquals("remote", parsed.expectedPeer.value)
        val invitation = f.control.createInvitation(f.caller, PeerId.parse("local"), parsed.endpoints)
        assertEquals("opaque", invitation.document.presentation); assertEquals(0, f.protocol.issuerReleases); invitation.release()
        assertEquals(1, f.protocol.issuerReleases)
        val confirmed = f.control.confirmInvitation(f.caller, "opaque", parsed.endpoints.single())
        assertTrue(f.directory.getSnapshot().targets.any { it.confirmationId == confirmed && it.ownerId == f.caller && it.expectedPeer == parsed.expectedPeer })
        assertEquals(0, f.probe.connects); assertTrue(f.sessionControl.getProtocolSessions().isEmpty())
        f.protocol.expired = true; assertTrue(runCatching { f.control.readInvitation(f.caller, "opaque") }.isFailure); f.host.shutdown()
    } }
    @Test fun `confirmed invitation reaches only its provisional protocol owner`() = runBlocking { withTimeout(5000) {
        exerciseConfirmedInvitation(qrOnly = false)
        exerciseConfirmedInvitation(qrOnly = true)
    } }

    private suspend fun exerciseConfirmedInvitation(qrOnly: Boolean) {
        val f = Fixture()
        f.host.initialize()
        f.protocol.invitations = true
        f.protocol.qrOnly = qrOnly
        if (qrOnly) {
            val direct = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
            assertTrue(runCatching { f.control.connect(f.caller, direct) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
            f.directory.clearTarget(f.caller, direct)
        }
        val parsed = f.control.readInvitation(f.caller, "opaque")
        val id = f.control.confirmInvitation(f.caller, "opaque", parsed.endpoints.single())
        assertTrue(runCatching { f.control.connect(f.caller, id) }.exceptionOrNull() is ServiceAccessException)
        assertTrue(runCatching { f.control.connectInvitation(f.caller, id, "other") }.exceptionOrNull() is ServiceAccessException)
        assertEquals(0, f.probe.connects)
        var owner: IProtocolInvitationAdmissionUsage? = null
        f.protocol.runAdmission = { usage ->
            owner = usage as IProtocolInvitationAdmissionUsage
            assertEquals("opaque", owner!!.getInvitationPresentation())
        }
        f.control.connectInvitation(f.caller, id, "opaque")
        assertEquals(1, f.probe.connects)
        assertNull(checkNotNull(owner).getInvitationPresentation())
        f.host.shutdown()
    }
    @Test fun `incompatible protocol feature contract cannot parse or connect`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); f.protocol.invitations = true; f.protocol.contractVersion = "2.0.0"
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.readInvitation(f.caller, "opaque") }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertTrue(runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.protocol.reads); assertEquals(0, f.probe.connects); f.host.shutdown()
    } }
    @Test fun `invitation preview works while session capability is unavailable`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize()
        try {
            val provider = f.probe.descriptor.id
            f.protocol.invitationPreview = true
            f.protocol.failure = PluginFailure(PluginFailureCode.Incompatible, "TEST_NO_SESSIONS")
            val parsed = f.control.readInvitation(f.caller, "opaque")
            assertEquals("remote", parsed.expectedPeer.value)
            assertTrue(runCatching { f.control.confirmInvitation(f.caller, "opaque", parsed.endpoints.single()) }
                .exceptionOrNull() is ProtocolCapabilityUnavailableException)
            assertTrue(runCatching { f.control.prepareInvitation(f.caller, PeerId.parse("local"), listOf(provider)) }
                .exceptionOrNull() is ProtocolCapabilityUnavailableException)
            assertEquals(1, f.protocol.reads)
            assertEquals(0, f.probe.preparations + f.probe.connects)
            assertTrue(f.directory.getSnapshot().targets.isEmpty())
        } finally { f.host.shutdown() }
    } }
    @Test fun `invitation capability gate precedes local Group or listener preparation`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val provider = f.probe.descriptor.id
        assertTrue(runCatching { f.control.prepareInvitation(f.caller, PeerId.parse("local"), listOf(provider)) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.probe.preparations); f.protocol.invitations = true
        val invitation = f.control.prepareInvitation(f.caller, PeerId.parse("local"), listOf(provider)); assertEquals("opaque", invitation.document.presentation); invitation.release()
        assertEquals(1, f.probe.preparations); assertEquals(0, f.probe.connects); f.host.shutdown()
    } }
    @Test fun `missing admission refuses unknown target and listener before physical effects`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize(); f.protocol.admissionAvailable = false
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.connect(f.caller, target) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertTrue(runCatching { f.control.listen(f.caller, f.probe.descriptor.id) { } }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertEquals(0, f.probe.connects); assertEquals(0, f.probe.listens); assertTrue(f.sessionControl.getProtocolSessions().isEmpty()); f.host.shutdown()
    } }
    @Test fun `foreign admission grants no close authority and no topology`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize(); f.protocol.foreignAdmission = true
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        assertTrue(runCatching { f.control.connect(f.caller, target) }.isFailure)
        assertEquals(0, f.protocol.admissionCloses); assertTrue(f.sessionControl.getProtocolSessions().isEmpty()); f.host.shutdown()
    } }
    @Test fun `authorized incoming unknown peer authenticates and stopping listener preserves transferred Session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(); f.host.initialize(); val delivered = CompletableDeferred<ProtocolSessionOwner>()
        val listening = launch { f.control.listen(f.caller, f.probe.descriptor.id) { delivered.complete(it) } }
        val session = delivered.await()
        assertTrue(runCatching { f.control.listen(f.caller, f.probe.descriptor.id) { } }.isFailure)
        assertEquals(1, f.probe.listens); assertEquals(0, f.probe.connects)
        listening.cancelAndJoin(); assertEquals(ProtocolSessionPhase.Authenticated, session.getSnapshot().phase); assertEquals(0, f.probe.wire.closes)
        f.host.shutdown(); assertEquals(1, f.probe.wire.closes)
    } }
    @Test fun `shutdown drains pending first identity before allocating Session`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize(); val entered = CompletableDeferred<Unit>()
        f.protocol.beforeAdmission = { entered.complete(Unit); awaitCancellation() }
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        val connecting = async { runCatching { f.control.connect(f.caller, target) } }
        entered.await(); assertTrue(f.sessionControl.getProtocolSessions().isEmpty()); f.host.shutdown()
        assertTrue(connecting.await().isFailure); assertEquals(1, f.probe.wire.closes)
    } }
    @Test fun `failed admission drains its provisional reader before physical close`() = runBlocking { withTimeout(5000) {
        val f = Fixture(false); f.host.initialize()
        val entered = CompletableDeferred<Unit>()
        val drained = CompletableDeferred<Unit>()
        f.probe.wire.waitForReader = entered
        f.probe.wire.readerDrained = drained
        var reader: Job? = null
        val observer = CoroutineScope(coroutineContext)
        f.protocol.runAdmission = { usage ->
            reader = observer.launch { usage.receive().collect { } }
            entered.await()
            error("Admission refused")
        }
        val target = f.directory.confirmTarget(f.caller, f.directory.getSnapshot().observations.single().id)
        try {
            val failure = runCatching { f.control.connect(f.caller, target) }.exceptionOrNull()
            assertEquals("Admission refused", failure?.message)
            assertEquals(1, f.probe.wire.closes)
            assertTrue(drained.isCompleted)
        } finally {
            reader?.cancelAndJoin()
            f.host.shutdown()
        }
    } }
    private class Fixture(knownPeer: Boolean = true) {
        val directory = PeerDirectory(); val caller = PluginInstanceId.new(); val protocol = Protocol(); val probe = Probe()
        lateinit var host: PluginRuntimeHost
        private val registry = SessionRegistry(PeerId.parse("local")); private val pool = ConnectionLeasePool(registry)
        private val hub = TransportRuntime { host.isCurrentPlugin(it) }
        val sessionControl = SessionDirectoryPlugin(registry, pool, protocol, { PluginInstanceId.new() })
        val control = ConfirmedConnectionDispatcher(directory, hub, pool, sessionControl, protocol, confirmInvitation = directory::confirmInvitationTarget) {
            it == caller
        }
        val source = directory.openSource(probe.descriptor.id)
        init {
            val manifest = PluginManifest(PluginId.parse("test.transport"), "test", "0.1.0", "*", roles = listOf(PluginRole.Transport))
            host = PluginRuntimeHost(listOf(HostPluginDefinition(TransportRuntime.declaration, { hub }), HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessionControl }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { control }), HostPluginDefinition(manifest, { probe }, attachNative = { p, c -> hub.attach(manifest, p, c) })))
            source.observe("remote", 1, TransportEndpoint.parse("opaque:target"), "not trusted", if (knownPeer) PeerId.parse("remote") else null)
        }
    }
    private class Protocol(private val inner: ProtocolSessionOwnerTest.Protocol = ProtocolSessionOwnerTest.Protocol()) : IProtocolControl by inner, IProtocolPairingControl, IProtocolAdmissionControl {
        fun setMode(mode: ProtocolAuthorizationMode?) { inner.authorizationMode = mode }
        var beforeAdmission: (suspend () -> Unit)? = null
        var lastAdmission: ProtocolAdmissionBinding? = null
        var admittedPeer = PeerId.parse("remote")
        var runAdmission: (suspend (IProtocolAdmissionUsage) -> Unit)? = null
        var contractVersion = "0.1.0"; var available = true; var admissionAvailable = true; var foreignAdmission = false; var admissionCloses = 0; var invitations = false; var expired = false; var reads = 0; var issuerReleases = 0
        var invitationPreview = false
        var qrOnly = false
        var failure: PluginFailure? = null
        var afterOpen: (suspend () -> Unit)? = null
        override fun getSnapshot() = ProtocolAvailability("test", "test", "test", if (available) listOf(ProvidedService(CapabilityId.parse("protocol.sessions"), contractVersion), ProvidedService(CapabilityId.parse("protocol.admission"), contractVersion)).filter { !qrOnly && (admissionAvailable || it.capabilityId.value != "protocol.admission") } +
            (if (qrOnly) listOf(ProvidedService(CapabilityId.parse("protocol.qr-admission"), contractVersion)) else emptyList()) +
            (if (invitations) listOf(ProvidedService(CapabilityId.parse("protocol.invitations"), contractVersion)) else emptyList()) +
            (if (invitationPreview) listOf(ProvidedService(CapabilityId.parse("protocol.invitation-preview"), contractVersion)) else emptyList()) else emptyList(), failure)
        override suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage): IProtocolAdmissionLease {
            beforeAdmission?.invoke()
            lastAdmission = binding
            runAdmission?.invoke(usage)
            return object : IProtocolAdmissionLease {
            override val binding = if (foreignAdmission) binding.copy(connectionId = ConnectionId.new()) else binding
            override val verifiedPeer = admittedPeer
            override val isCurrent = true
            override suspend fun bindSession(binding: ProtocolSessionBinding, final: IProtocolConnectionUsage): IProtocolSessionLease {
                assertFalse(usage.isActive); assertEquals(this.binding.connectionId, binding.connectionId); assertEquals(verifiedPeer, binding.expectedPeer)
                return inner.openSession(binding, final).also { afterOpen?.invoke() }
            }
            override suspend fun close() { admissionCloses++ }
        }
        }
        override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget {
            reads++; return ProtocolInvitationTarget(PeerId.parse("remote"), listOf(ProtocolInvitationEndpoint(TransportProviderId.parse("test.wan"), TransportEndpoint.parse("opaque:target"))), java.time.Instant.now().plusSeconds(if (expired) -60 else 60))
        }
        override suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: java.time.Instant, resources: IResourceScope): ProtocolInvitationDocument {
            resources.defer { issuerReleases++ }; return ProtocolInvitationDocument("opaque", expiresAt)
        }
    }
    private class Probe : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener {
        var wire = ProtocolSessionOwnerTest.Wire(); var lastRequest: TransportConnectRequest? = null; var connects = 0; var listens = 0; var preparations = 0; var beforeReturn: (suspend () -> Unit)? = null
        override fun accept(): kotlinx.coroutines.flow.Flow<ITransportConnection> = kotlinx.coroutines.flow.flow { listens++; emit(wire); awaitCancellation() }
        override val descriptor get() = wire.descriptor
        override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> { preparations++; return listOf(TransportEndpoint.parse("opaque:target")) }
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection { lastRequest = request; connects++; beforeReturn?.invoke(); return wire }
    }
}
