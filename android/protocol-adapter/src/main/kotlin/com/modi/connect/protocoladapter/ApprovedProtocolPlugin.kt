package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.protocol.Packet
import com.modi.protocol.PacketType
import com.modi.protocol.PacketHeaderCodec
import com.modi.protocol.LinkType
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

/** Approved binary consumer, not an application-owned protocol. No old HELLO/anonymous fallback,
 * invented envelope, authentication or channel grant exists in this 0.1.1 profile. */
class ApprovedProtocolPlugin : IPlugin, IServicePlugin, IProtocolStatus, IProtocolControl, IProtocolPairingControl, IProtocolAdmissionControl {
    private val gate = Any()
    private var active = false
    private var instance: PluginInstanceId? = null
    private val artifact: ProtocolAvailability
    init {
        require(ApprovedProtocolMetadata.version == "0.1.1") { "No approved binary bridge for this artifact" }
        artifact = ProtocolAvailability(ApprovedProtocolMetadata.version, ApprovedProtocolMetadata.commit, ApprovedProtocolMetadata.vectors,
            listOf(ProvidedService(CapabilityId.parse("protocol.legacy-codec"), "0.1.0")),
            PluginFailure(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION"))
    }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        // Actual public codec from the verified JAR, bounded local bytes only. Never sends a HELLO.
        val codec = PacketHeaderCodec(); val packet = Packet(PacketType.DATA, LinkType.WIFI_LAN, 7u, byteArrayOf(1, 2, 3))
        val actual = codec.decode(codec.encode(packet))
        check(actual != null && actual.type == packet.type && actual.sequence == packet.sequence && actual.payload.contentEquals(packet.payload)) {
            "Approved binary codec self-check failed"
        }
        currentCoroutineContext().ensureActive(); synchronized(gate) { instance = context.instanceId; active = true }
    }
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("protocol.status"), IProtocolStatus::class.java) { this }
    }
    override fun getSnapshot(): ProtocolAvailability = synchronized(gate) {
        if (active) artifact else ProtocolAvailability(artifact.artifactVersion, artifact.sourceCommit, artifact.vectorSha256,
            artifact.supportedFeatures, PluginFailure(PluginFailureCode.Unavailable, "PROTOCOL_PLUGIN_NOT_ACTIVE"))
    }
    override fun isCurrentAuthenticated(binding: ProtocolSessionBinding) = false // No approved session/authentication API in this profile.
    override suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease {
        currentCoroutineContext().ensureActive()
        require(binding == usage.binding && usage.isActive && binding.localPeer != binding.expectedPeer &&
            PeerId.tryParse(binding.localPeer.value) != null && PeerId.tryParse(binding.expectedPeer.value) != null &&
            SessionId.tryParse(binding.sessionId.value) != null && binding.connectionId.value != java.util.UUID(0, 0) && binding.connectionGeneration.value > 0) {
            "Invalid/stale protocol target or usage binding"
        }
        synchronized(gate) {
            if (!active) throw ProtocolCapabilityUnavailableException("PROTOCOL_PLUGIN_NOT_ACTIVE")
            require(usage.ownerId == instance) { "Byte usage belongs to another plugin load" }
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION")
        }
    }
    override suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: java.time.Instant,
        resources: IResourceScope): ProtocolInvitationDocument {
        currentCoroutineContext().ensureActive(); throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")
    }
    override suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage): IProtocolAdmissionLease {
        currentCoroutineContext().ensureActive(); throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
    }
    override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget {
        currentCoroutineContext().ensureActive(); throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")
    }
    override suspend fun release() { synchronized(gate) { active = false } }
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.protocol"), "modi.core", "0.1.0", "^0.1.8",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(CapabilityId.parse("protocol.status"), "0.1.0")))
    }
}
