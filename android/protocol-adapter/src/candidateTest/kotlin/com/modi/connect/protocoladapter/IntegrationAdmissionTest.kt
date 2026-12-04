package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.HostIdentityCrypto
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.peers.PeerTrustState
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.peers.PeerDirectory
import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.OwnedResourceScope
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.sessions.ConfirmedConnectionDispatcher
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.ProtocolSessionOwner
import com.modi.connect.sessions.SessionDirectoryPlugin
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.TransportRuntime
import com.modi.connect.state.DurableRecoveryOperation
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.ProtectedLocalIdentity
import com.modi.connect.state.QrInvitationUse
import com.modi.connect.state.RememberedPeerPolicy
import com.modi.connect.state.StatePeerMemoryStore
import com.modi.connect.state.StoredAdmission
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.emitAll
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.receiveAsFlow
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.time.Duration
import java.time.Instant
import java.util.concurrent.atomic.AtomicReference
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

class IntegrationAdmissionTest {
    @Test fun issuedQrAdmitsAndTransfersFragmentedByteStream() = runBlocking {
        org.junit.Assume.assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        val root = Files.createTempDirectory("modi-product-qr-").toFile()
        val resources = OwnedResourceScope()
        try {
            val leftRoot = File(root, "left")
            val rightRoot = File(root, "right")
            val leftIdentity = protectedIdentity(leftRoot)
            val rightIdentity = protectedIdentity(rightRoot)
            NextCoreStateStore.openBound(leftRoot, leftIdentity, HostIdentityCrypto::initialPeerId).use { leftState ->
                NextCoreStateStore.openBound(rightRoot, rightIdentity, HostIdentityCrypto::initialPeerId).use { rightState ->
                    val left = peer(leftState, leftIdentity)
                    val right = peer(rightState, rightIdentity)
                    try {
                        left.host.initialize()
                        right.host.initialize()
                        exerciseAdmission(left, right, resources)
                        assertTrue(leftState.getSnapshot().admissions!!.single().confirmed)
                        assertTrue(rightState.getSnapshot().admissions!!.single().confirmed)
                    } finally {
                        try { right.host.shutdown() } finally { left.host.shutdown() }
                    }
                }
            }
        } finally {
            resources.stop()
            check(root.deleteRecursively())
        }
    }

    @Test fun durableTrustPersistsAcrossHostRestartForExplicitAndRetainedReconnectAndRejectsRevokedPeer() = runBlocking {
        org.junit.Assume.assumeTrue(ApprovedProtocolMetadata.version == "0.2.0-alpha.1")
        for (mode in listOf(TransportDeliveryMode.Message, TransportDeliveryMode.ByteStream)) {
            val root = Files.createTempDirectory("modi-product-reconnect-").toFile()
            try {
                val leftRoot = File(root, "left")
                val rightRoot = File(root, "right")
                val leftKeySecret = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
                val rightKeySecret = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
                val provider = TransportProviderId.parse("community.test")
                val endpoint = TransportEndpoint.parse("fixture:reconnect")
                val network = SimulatedNetwork(provider, mode)
                val startNano = System.nanoTime()
                val nowUs = { (System.nanoTime() - startNano) / 1000 + 1 }

                // Phase 1: QR admission (entry=1) + in-process TrustedReconnect via DurableRecoveryOperation (entry=4).
                val (expectedLogicalSession, leftPeer, rightPeer) = run {
                    val leftIdentity = protectedIdentityWithKey(leftRoot, leftKeySecret)
                    val rightIdentity = protectedIdentityWithKey(rightRoot, rightKeySecret)
                    NextCoreStateStore.openBound(leftRoot, leftIdentity, HostIdentityCrypto::initialPeerId).use { leftState ->
                        NextCoreStateStore.openBound(rightRoot, rightIdentity, HostIdentityCrypto::initialPeerId).use { rightState ->
                            val leftHost = PeerStack(leftState, leftIdentity, network, "business.audio.send", nowUs)
                            val rightHost = PeerStack(rightState, rightIdentity, network, "business.audio.receive", nowUs)
                            try {
                                leftHost.initialize()
                                rightHost.initialize()
                                val localLeftPeer = leftHost.localPeer
                                val localRightPeer = rightHost.localPeer

                                val status = leftHost.protocol.getSnapshot()
                                assertNull(status.failure)
                                assertTrue(status.supportedFeatures.any { it.capabilityId.value == "protocol.admission" && it.contractVersion == "0.1.0" })
                                assertTrue(status.supportedFeatures.any { it.capabilityId.value == "protocol.sessions" && it.contractVersion == "0.1.0" })

                                withTimeout(15_000) {
                                    val accepted = Channel<ProtocolSessionOwner>(Channel.UNLIMITED)
                                    val listening = launch {
                                        rightHost.connections.listen(rightHost.caller, provider) { accepted.trySend(it) }
                                    }
                                    rightHost.transport.awaitListening()
                                    try {
                                        val invitation = rightHost.connections.prepareInvitation(rightHost.caller, localRightPeer, listOf(provider))
                                        val qrConfirmation = leftHost.connections.confirmInvitation(leftHost.caller,
                                            invitation.document.presentation, ProtocolInvitationEndpoint(provider, endpoint))
                                        val qrInitiator = leftHost.connections.connectInvitation(leftHost.caller, qrConfirmation,
                                            invitation.document.presentation)
                                        val qrResponder = accepted.receive()

                                        assertEquals(localRightPeer, qrInitiator.getLongTermPeer())
                                        assertEquals(localLeftPeer, qrResponder.getLongTermPeer())
                                        leftHost.peers.rememberPeer(localRightPeer, "right")
                                        rightHost.peers.rememberPeer(localLeftPeer, "left")
                                        waitCapabilities(qrInitiator, "business.audio.receive")
                                        waitCapabilities(qrResponder, "business.audio.send")

                                        val leftSaved = leftState.getSnapshot().admissions!!.single()
                                        val rightSaved = rightState.getSnapshot().admissions!!.single()
                                        assertTrue(leftSaved.confirmed)
                                        assertTrue(rightSaved.confirmed)
                                        assertEquals(leftSaved.logicalSession, rightSaved.logicalSession)

                                        val retained = leftHost.connections.retainAuthenticatedTarget(leftHost.caller, qrConfirmation, qrInitiator)
                                        leftHost.peers.clearTarget(leftHost.caller, qrConfirmation)
                                        invitation.release()
                                        coroutineScope { launch { qrInitiator.close() }; launch { qrResponder.close() } }

                                        leftState.beginManualRecovery("client.audio", localRightPeer, provider)
                                        var retainedInitiator: ProtocolSessionOwner? = null
                                        val recovery = DurableRecoveryOperation(leftState, "client.audio",
                                            authorized = { leftHost.peers.getSnapshot().peers.any { it.id == localRightPeer && it.trust == PeerTrustState.Remembered } },
                                            cleanup = { },
                                            restore = {
                                                retainedInitiator = leftHost.connections.connectRetained(leftHost.caller, retained)
                                                retainedInitiator!!.getSnapshot().phase == ProtocolSessionPhase.Authenticated
                                            },
                                            notify = { },
                                            retryDelayMillis = 20,
                                        )
                                        assertTrue(recovery.run())
                                        assertNotNull(retainedInitiator)
                                        assertEquals(ConnectionIntent.TrustedReconnect, leftHost.transport.lastConnectRequest?.intent)
                                        val retainedResponder = accepted.receive()
                                        assertEquals("initiator=${retainedInitiator!!.getSnapshot()}", localRightPeer, retainedInitiator!!.getLongTermPeer())
                                        assertEquals("responder=${retainedResponder.getSnapshot()}", localLeftPeer, retainedResponder.getLongTermPeer())
                                        waitCapabilities(retainedInitiator!!, "business.audio.receive")
                                        waitCapabilities(retainedResponder, "business.audio.send")

                                        recovery.stop()
                                        leftHost.connections.releaseRetainedTarget(leftHost.caller, retained)
                                        coroutineScope { launch { retainedInitiator!!.close() }; launch { retainedResponder.close() } }
                                        Triple(leftSaved.logicalSession, localLeftPeer, localRightPeer)
                                    } finally {
                                        listening.cancelAndJoin()
                                    }
                                }
                            } finally {
                                try { rightHost.shutdown() } finally { leftHost.shutdown() }
                            }
                        }
                    }
                }

                // Phase 2: Full host + NextCoreStateStore restart -> non-QR ExplicitTarget reconnect (entry=4) + revocation rejection.
                run {
                    val leftIdentity = protectedIdentityWithKey(leftRoot, leftKeySecret)
                    val rightIdentity = protectedIdentityWithKey(rightRoot, rightKeySecret)
                    NextCoreStateStore.openBound(leftRoot, leftIdentity, HostIdentityCrypto::initialPeerId).use { leftState ->
                        NextCoreStateStore.openBound(rightRoot, rightIdentity, HostIdentityCrypto::initialPeerId).use { rightState ->
                            assertEquals(expectedLogicalSession, leftState.getSnapshot().admissions!!.single().logicalSession)
                            assertEquals(expectedLogicalSession, rightState.getSnapshot().admissions!!.single().logicalSession)

                            val leftHost = PeerStack(leftState, leftIdentity, network, "business.audio.send", nowUs)
                            val rightHost = PeerStack(rightState, rightIdentity, network, "business.audio.receive", nowUs)
                            try {
                                leftHost.initialize()
                                rightHost.initialize()

                                withTimeout(15_000) {
                                    val accepted = Channel<ProtocolSessionOwner>(Channel.UNLIMITED)
                                    val listening = launch {
                                        rightHost.connections.listen(rightHost.caller, provider) { accepted.trySend(it) }
                                    }
                                    rightHost.transport.awaitListening()
                                    try {
                                        val source = leftHost.peers.openSource(provider)
                                        source.observe("right", 1, endpoint, "Right Host", rightPeer, Duration.ofMinutes(2))
                                        val explicitTarget = leftHost.peers.confirmTarget(leftHost.caller, leftHost.peers.getSnapshot().observations.single().id)
                                        val reconnectedInitiator = leftHost.connections.connect(leftHost.caller, explicitTarget)
                                        leftHost.peers.clearTarget(leftHost.caller, explicitTarget)
                                        val reconnectedResponder = accepted.receive()

                                        assertEquals(ConnectionIntent.ExplicitTarget, leftHost.transport.lastConnectRequest?.intent)
                                        assertEquals(rightPeer, reconnectedInitiator.getLongTermPeer())
                                        assertEquals(leftPeer, reconnectedResponder.getLongTermPeer())
                                        assertEquals(1, leftState.getSnapshot().admissions!!.size)
                                        assertEquals(1, rightState.getSnapshot().admissions!!.size)
                                        waitCapabilities(reconnectedInitiator, "business.audio.receive")
                                        waitCapabilities(reconnectedResponder, "business.audio.send")

                                        // Live revocation immediately withdraws reconnected session authority on responder.
                                        rightHost.peers.revokePeer(leftPeer)
                                        assertFalse(rightHost.protocol.isCurrentAuthenticated(reconnectedResponder.getSnapshot().binding))
                                        assertEquals(ProtocolSessionPhase.Revoked, reconnectedResponder.getSnapshot().phase)
                                        coroutineScope { launch { reconnectedInitiator.close() }; launch { reconnectedResponder.close() } }

                                        // Subsequent entry=4 reconnect is rejected by responder because leftPeer is revoked.
                                        val rejectedByResponder = leftHost.peers.confirmTarget(leftHost.caller, leftHost.peers.getSnapshot().observations.single().id)
                                        assertTrue(runCatching { leftHost.connections.connect(leftHost.caller, rejectedByResponder) }.isFailure)
                                        leftHost.peers.clearTarget(leftHost.caller, rejectedByResponder)
                                        assertTrue(accepted.tryReceive().isFailure)

                                        // Revoking rightPeer locally on left also rejects outgoing entry=4 reconnect before authentication.
                                        leftHost.peers.revokePeer(rightPeer)
                                        val rejectedLocally = leftHost.peers.confirmTarget(leftHost.caller, leftHost.peers.getSnapshot().observations.single().id)
                                        assertTrue(runCatching { leftHost.connections.connect(leftHost.caller, rejectedLocally) }.isFailure)
                                        leftHost.peers.clearTarget(leftHost.caller, rejectedLocally)

                                        var waitAttempts = 0
                                        while (waitAttempts < 50 && rightHost.connections.getListenerFailures().size < 2) {
                                            delay(20)
                                            waitAttempts++
                                        }
                                        assertEquals(2, rightHost.connections.getListenerFailures().size)
                                    } finally {
                                        listening.cancelAndJoin()
                                    }
                                }
                            } finally {
                                try { rightHost.shutdown() } finally { leftHost.shutdown() }
                            }
                        }
                    }
                }
            } finally {
                check(root.deleteRecursively())
            }
        }
    }

    private suspend fun waitCapabilities(session: ProtocolSessionOwner, expectedCapability: String) {
        repeat(50) {
            if (session.getSnapshot().peerCapabilities.any { it.capabilityId.value == expectedCapability }) return
            delay(25)
        }
        assertTrue(session.getSnapshot().peerCapabilities.any { it.capabilityId.value == expectedCapability })
    }

    private fun protectedIdentityWithKey(root: File, key: SecretKey): ProtectedLocalIdentity {
        root.mkdirs()
        return ProtectedLocalIdentity(root, protect = { secret ->
            val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key) }
            cipher.iv + cipher.doFinal(secret)
        }, unprotect = { blob ->
            Cipher.getInstance("AES/GCM/NoPadding").run {
                init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, blob, 0, 12))
                doFinal(blob, 12, blob.size - 12)
            }
        }, derivePublicKey = HostIdentityCrypto::publicKey, signExact = HostIdentityCrypto::sign)
    }

    private class SimulatedNetwork(provider: TransportProviderId, mode: TransportDeliveryMode) {
        val descriptor = TransportProviderDescriptor(provider, mode, 1200)
        private val listener = AtomicReference<PeerTransport?>(null)
        fun registerListener(transport: PeerTransport?) = listener.set(transport)
        fun requireListener(): PeerTransport = listener.get() ?: throw IOException("No active listener")
    }

    private class PeerStack(
        state: NextCoreStateStore,
        identity: ProtectedLocalIdentity,
        network: SimulatedNetwork,
        localCapability: String,
        nowUs: () -> Long,
    ) {
        val localPeer = PeerId.parse(state.getSnapshot().localPeer)
        val caller = PluginInstanceId.new()
        val peers = PeerDirectory(StatePeerMemoryStore(state))
        private val registry = SessionRegistry(localPeer)
        private val pool = ConnectionLeasePool(registry)
        val protocol = ApprovedProtocolPlugin(localPeer, Authority(state, identity), nowUs)
        lateinit var host: PluginRuntimeHost
        private val transports = TransportRuntime { it == caller || host.isCurrentPlugin(it) }
        val sessions = SessionDirectoryPlugin(registry, pool, protocol,
            { host.snapshots.single { it.id.value == "core.protocol" }.instanceId },
            sessionAuthenticated = { session, resources ->
                session.publishLocalCapabilities({ listOf(ProvidedService(CapabilityId.parse(localCapability), "0.1.0")) }, resources)
            })
        val connections = ConfirmedConnectionDispatcher(peers, transports, pool, sessions, protocol,
            confirmInvitation = peers::confirmInvitationTarget) { it == caller || host.isCurrentPlugin(it) }
        val transport = PeerTransport(network)

        init {
            val transportManifest = PluginManifest(PluginId.parse("test.transport"), "modi.test", "0.1.0", "*", roles = listOf(PluginRole.Transport))
            host = PluginRuntimeHost(listOf(
                HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
                HostPluginDefinition(TransportRuntime.declaration, { transports }),
                HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
                HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { connections }),
                HostPluginDefinition(transportManifest, { transport }, attachNative = { p, r -> transports.attach(transportManifest, p, r) }),
            ))
        }

        suspend fun initialize() = host.initialize()
        suspend fun shutdown() {
            try { host.shutdown() }
            finally { peers.close() }
        }
    }

    private class PeerTransport(private val network: SimulatedNetwork) : IPlugin, ITransport, ITransportConnector, ITransportPreparation, ITransportListener {
        @Volatile private var incoming: Channel<ITransportConnection>? = null
        @Volatile private var listeningReady = CompletableDeferred<Unit>()
        override val descriptor get() = network.descriptor
        @Volatile var lastConnectRequest: TransportConnectRequest? = null
            private set

        suspend fun awaitListening() = listeningReady.await()
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() {
            network.registerListener(null)
            incoming?.close()
        }
        override suspend fun prepareLocalEndpoints(): List<TransportEndpoint> = listOf(TransportEndpoint.parse("fixture:reconnect"))
        override fun accept(): Flow<ITransportConnection> = flow {
            val channel = Channel<ITransportConnection>(Channel.UNLIMITED)
            incoming = channel
            network.registerListener(this@PeerTransport)
            listeningReady.complete(Unit)
            try { emitAll(channel.receiveAsFlow()) }
            finally {
                network.registerListener(null)
                listeningReady = CompletableDeferred()
            }
        }
        override suspend fun connect(request: TransportConnectRequest): ITransportConnection {
            lastConnectRequest = request
            val listener = network.requireListener()
            val client = DuplexConnection(network.descriptor)
            val server = DuplexConnection(network.descriptor)
            client.other = server
            server.other = client
            checkNotNull(listener.incoming).send(server)
            return client
        }
    }

    private class DuplexConnection(override val descriptor: TransportProviderDescriptor) : ITransportConnection {
        private val inbound = Channel<ByteArray>(Channel.UNLIMITED)
        lateinit var other: DuplexConnection
        override val id = ConnectionId.new()
        @Volatile override var state = TransportConnectionState.Connected
            private set

        override suspend fun send(payload: ByteArray): TransportSendReceipt {
            if (state != TransportConnectionState.Connected) throw IOException("Connection closed")
            if (descriptor.deliveryMode == TransportDeliveryMode.ByteStream && payload.size > 11) {
                other.inbound.send(payload.copyOfRange(0, 11))
                other.inbound.send(payload.copyOfRange(11, payload.size))
            } else {
                other.inbound.send(payload.copyOf())
            }
            return TransportSendReceipt(payload.size)
        }

        override fun receive(): Flow<ByteArray> = inbound.receiveAsFlow()

        override suspend fun close() {
            state = TransportConnectionState.Closed
            inbound.close()
            other.inbound.close()
        }
    }

    private data class Host(val peer: PeerId, val plugin: ApprovedProtocolPlugin, val host: PluginRuntimeHost) {
        val owner get() = host.snapshots.single().instanceId
    }

    private fun peer(store: NextCoreStateStore, identity: ProtectedLocalIdentity): Host {
        val peer = PeerId.parse(store.getSnapshot().localPeer)
        val start = System.nanoTime()
        val plugin = ApprovedProtocolPlugin(peer, Authority(store, identity)) { (System.nanoTime() - start) / 1000 + 1 }
        return Host(peer, plugin, PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin }))))
    }

    private suspend fun exerciseAdmission(left: Host, right: Host, resources: IResourceScope) = withTimeout(10_000) {
        val provider = TransportProviderId.parse("community.test")
        val descriptor = TransportProviderDescriptor(provider, TransportDeliveryMode.ByteStream, 1200)
        val invitation = right.plugin.createInvitation(right.peer,
            listOf(ProtocolInvitationEndpoint(provider, TransportEndpoint.parse("fixture:qr"))),
            Instant.now().plusSeconds(60), resources)
        val connection = ConnectionId.new()
        val generation = ExecutionGeneration.from(1)
        val leftWire = Wire(ProtocolAdmissionBinding(left.peer, right.peer, connection, generation, false), descriptor, invitation.presentation)
        val rightWire = Wire(ProtocolAdmissionBinding(right.peer, null, connection, generation, true), descriptor, null)
        leftWire.other = rightWire
        rightWire.other = leftWire
        val accepting = async { right.plugin.admit(rightWire.binding, rightWire) }
        val initiator = left.plugin.admit(leftWire.binding, leftWire)
        try {
            val responder = accepting.await()
            try {
                assertEquals(right.peer, initiator.verifiedPeer)
                assertEquals(left.peer, responder.verifiedPeer)
                val leftUsage = leftWire.bind(left.owner, right.peer)
                val rightUsage = rightWire.bind(right.owner, left.peer)
                val leftSession = initiator.bindSession(leftUsage.binding, leftUsage)
                try {
                    val rightSession = responder.bindSession(rightUsage.binding, rightUsage)
                    try {
                        assertTrue(left.plugin.isCurrentAuthenticated(leftUsage.binding))
                        assertTrue(right.plugin.isCurrentAuthenticated(rightUsage.binding))
                        (leftSession as IProtocolLocalCapabilities).updateLocalCapabilities(
                            listOf(ProvidedService(CapabilityId.parse("business.audio.send"), "0.1.0")))
                        (rightSession as IProtocolLocalCapabilities).updateLocalCapabilities(
                            listOf(ProvidedService(CapabilityId.parse("business.audio.receive"), "0.1.0")))
                        leftSession.updateLocalCapabilities(emptyList())
                    } finally { rightSession.close() }
                } finally { leftSession.close() }
                assertEquals(1, leftUsage.releases)
                assertEquals(1, rightUsage.releases)
            } finally { responder.close() }
        } finally { initiator.close() }

        val idleInput = Wire(rightWire.binding.copy(connectionId = ConnectionId.new()), descriptor, null)
        val waiting = async { right.plugin.admit(idleInput.binding, idleInput) }
        idleInput.reading.await()
        right.plugin.release()
        waiting.join()
        assertTrue(waiting.isCancelled)
        assertTrue(idleInput.readerStopped.isCompleted)
    }

    private fun protectedIdentity(root: File): ProtectedLocalIdentity {
        val key = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()
        return ProtectedLocalIdentity(root, protect = { secret ->
            val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key) }
            cipher.iv + cipher.doFinal(secret)
        }, unprotect = { blob ->
            Cipher.getInstance("AES/GCM/NoPadding").run {
                init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, blob, 0, 12))
                doFinal(blob, 12, blob.size - 12)
            }
        }, derivePublicKey = HostIdentityCrypto::publicKey, signExact = HostIdentityCrypto::sign)
    }

    private class Authority(private val store: NextCoreStateStore, private val identity: ProtectedLocalIdentity) : IProtocolAdmissionAuthority {
        override fun readPublicKey() = identity.readPublicKey()
        override fun sign(publicKey: ByteArray, exactMessage: ByteArray) = identity.sign(publicKey, exactMessage)
        override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long) =
            evaluate(use.verifiedPeer) != null && store.tryConsumeQrInvitation(
                QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, 1, use.expiresAtUnixSeconds), nowUnixSeconds)
        override fun evaluate(verifiedPeer: PeerId): Long? {
            val current = store.getSnapshot()
            if (current.trustDomain != null ||
                current.peers.any { it.id == verifiedPeer.value && it.policy == RememberedPeerPolicy.Revoked }
            ) return null
            return current.revision.coerceAtLeast(1)
        }
        override fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))? {
            if (evaluate(evidence.verifiedPeer) == null) return null
            val pending = store.stageLongTermAdmission(StoredAdmission(evidence.instance, evidence.logicalSession,
                evidence.localPeer.value, evidence.verifiedPeer.value, evidence.identityAlgorithm, evidence.publicKey,
                evidence.bindingDigest, evidence.mechanismDigest, evidence.authorization, evidence.revision,
                evidence.deadline, evidence.permissionDigest, false))
            val isCurrent = { store.isCurrentConfirmedAdmission(pending) }
            return {
                store.confirmLongTermAdmission(pending)
                isCurrent
            }
        }
        override fun resolveReconnect(expectedPeer: PeerId?, logicalSession: String?): ProtocolConfirmedAdmission? {
            if (expectedPeer == null && logicalSession.isNullOrEmpty()) return null
            val current = store.getSnapshot()
            val admissions = current.admissions
            if (current.trustDomain != null || admissions.isNullOrEmpty()) return null
            val matched = admissions.lastOrNull { item ->
                item.confirmed && item.localPeer == current.localPeer && item.remotePeer != current.localPeer &&
                    item.identityAlgorithm == 1 && item.publicKey.length == 64 && item.grantRevision > 0 &&
                    (expectedPeer == null || item.remotePeer == expectedPeer.value) &&
                    (logicalSession == null || item.logicalSession == logicalSession) &&
                    current.peers.none { known -> known.id == item.remotePeer && known.policy == RememberedPeerPolicy.Revoked }
            } ?: return null
            return ProtocolConfirmedAdmission(matched.logicalSession, PeerId.parse(matched.remotePeer),
                matched.identityAlgorithm, matched.publicKey, matched.authorization, matched.grantRevision,
                matched.grantDeadline, matched.permissionDigest)
        }
        override fun stageReconnect(admission: ProtocolConfirmedAdmission): (() -> (() -> Boolean))? {
            if (!isReconnectCurrent(admission)) return null
            val isCurrent = {
                try { isReconnectCurrent(admission) }
                catch (_: IllegalStateException) { false }
            }
            return {
                check(isReconnectCurrent(admission)) { "Admission confirmation has no live authority" }
                isCurrent
            }
        }
        private fun isReconnectCurrent(admission: ProtocolConfirmedAdmission): Boolean {
            val current = store.getSnapshot()
            return current.trustDomain == null &&
                current.peers.none { it.id == admission.verifiedPeer.value && it.policy == RememberedPeerPolicy.Revoked } &&
                current.admissions?.any { item ->
                    item.confirmed && item.localPeer == current.localPeer &&
                        item.logicalSession == admission.logicalSession &&
                        item.remotePeer == admission.verifiedPeer.value &&
                        item.identityAlgorithm == admission.identityAlgorithm &&
                        item.publicKey == admission.publicKey &&
                        item.authorization == admission.authorization &&
                        item.grantRevision == admission.revision &&
                        item.grantDeadline == admission.deadline &&
                        item.permissionDigest == admission.permissionDigest
                } == true
        }
    }

    private class Wire(override val binding: ProtocolAdmissionBinding, override val descriptor: TransportProviderDescriptor,
        private val invitation: String?) : IProtocolInvitationAdmissionUsage {
        private val incoming = Channel<ByteArray>(32)
        val reading = CompletableDeferred<Unit>()
        val readerStopped = CompletableDeferred<Unit>()
        lateinit var other: Wire
        override var isActive = true
            private set

        override fun getInvitationPresentation(): String? = invitation.takeIf { isActive }
        override suspend fun send(bytes: ByteArray): TransportSendReceipt {
            other.incoming.send(bytes.copyOfRange(0, 11))
            other.incoming.send(bytes.copyOfRange(11, bytes.size))
            return TransportSendReceipt(bytes.size)
        }
        override fun receive() = flow {
            reading.complete(Unit)
            try { emitAll(incoming.receiveAsFlow()) }
            finally { readerStopped.complete(Unit) }
        }

        fun bind(owner: PluginInstanceId, verified: PeerId): BoundUsage {
            isActive = false
            return BoundUsage(this, owner, ProtocolSessionBinding(binding.localPeer, verified,
                SessionId.parse(java.util.UUID.randomUUID().toString()), binding.connectionId, binding.attemptGeneration))
        }
    }

    private class BoundUsage(private val wire: Wire, override val ownerId: PluginInstanceId,
        override val binding: ProtocolSessionBinding) : IProtocolConnectionUsage {
        var releases = 0
            private set
        override val descriptor get() = wire.descriptor
        override val isActive get() = releases == 0
        override suspend fun send(bytes: ByteArray) = wire.send(bytes)
        override fun receive() = wire.receive()
        override suspend fun release() { releases++ }
    }
}
