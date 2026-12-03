package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.HostIdentityCrypto
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.OwnedResourceScope
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.ProtectedLocalIdentity
import com.modi.connect.state.QrInvitationUse
import com.modi.connect.state.StoredAdmission
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.emitAll
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.receiveAsFlow
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.time.Instant
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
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
        override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long) = store.tryConsumeQrInvitation(
            QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, 1, use.expiresAtUnixSeconds), nowUnixSeconds)
        override fun evaluate(verifiedPeer: PeerId) = 1L
        override fun stage(evidence: ProtocolAdmissionEvidence): () -> (() -> Boolean) {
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
