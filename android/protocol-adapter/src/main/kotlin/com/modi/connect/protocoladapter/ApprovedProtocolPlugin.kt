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
class ApprovedProtocolPlugin(
    private val localPeer: PeerId?,
    readPublicKey: (() -> ByteArray)?,
    private val wallClock: () -> java.time.Instant = java.time.Instant::now,
) : IPlugin, IServicePlugin, IProtocolStatus, IProtocolControl, IProtocolPairingControl, IProtocolAdmissionControl {
    constructor(localPeer: PeerId, readPublicKey: (() -> ByteArray)?) : this(localPeer, readPublicKey, java.time.Instant::now)
    constructor() : this(null, null, java.time.Instant::now)
    constructor(
        localPeer: PeerId,
        authority: IProtocolAdmissionAuthority,
        monotonicClock: () -> Long,
    ) : this(localPeer, authority, monotonicClock, java.time.Instant::now)
    constructor(
        localPeer: PeerId,
        authority: IProtocolAdmissionAuthority,
        monotonicClock: () -> Long,
        wallClock: () -> java.time.Instant,
    ) : this(localPeer, authority::readPublicKey, wallClock) {
        this.authority = authority
        this.monotonicClock = monotonicClock
    }
    constructor(
        localPeer: PeerId,
        authority: IProtocolAdmissionAuthority,
        monotonicClock: () -> Long,
        wallClock: () -> java.time.Instant,
        transportProviders: (() -> List<com.modi.connect.core.transports.TransportProviderDescriptor>)?,
    ) : this(localPeer, authority, monotonicClock, wallClock) {
        this.transportProviders = transportProviders
    }

    private var authority: IProtocolAdmissionAuthority? = null
    private var monotonicClock: (() -> Long)? = null
    private var transportProviders: (() -> List<com.modi.connect.core.transports.TransportProviderDescriptor>)? = null
    private var admission: ProtocolIntegrationAdmission? = null

    private val gate = Any()
    private var active = false
    private var instance: PluginInstanceId? = null
    private val invitationIssuer = readPublicKey?.let {
        ProtocolInvitationIssuer(requireNotNull(localPeer), it, wallClock)
    }
    private var artifact = availability(emptyList(), PluginFailureCode.Unavailable, "PROTOCOL_PLUGIN_NOT_ACTIVE")

    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive()
        val loaded = try {
            val capabilities = if (ApprovedProtocolMetadata.verifyIntegration()) {
                listOf("protocol.native-abi1", "protocol.invitation-preview")
            } else {
                verifyCodec()
                listOf("protocol.legacy-codec")
            }
            availability(capabilities.map { ProvidedService(CapabilityId.parse(it), "0.1.0") },
                PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION")
        } catch (_: LinkageError) {
            artifactLoadFailed()
        } catch (_: IllegalStateException) {
            artifactLoadFailed()
        }
        currentCoroutineContext().ensureActive()
        synchronized(gate) {
            artifact = loaded
            instance = context.instanceId
            active = true
            val policy = authority
            if (policy != null && loaded.supportedFeatures.any { it.capabilityId.value == "protocol.native-abi1" }) {
                admission = ApprovedProtocolMetadata.createAdmission(checkNotNull(localPeer), policy,
                    checkNotNull(invitationIssuer), context.resources, checkNotNull(monotonicClock), wallClock,
                    transportProviders ?: ::emptyList)
                if (admission != null) {
                    val features = loaded.supportedFeatures +
                        listOf("protocol.invitations", "protocol.qr-admission", "protocol.admission", "protocol.sessions")
                            .map { ProvidedService(CapabilityId.parse(it), "0.1.0") }
                    artifact = ProtocolAvailability(loaded.artifactVersion, loaded.sourceCommit, loaded.vectorSha256, features)
                }
            }
        }
    }

    private fun verifyCodec() {
        check(ApprovedProtocolMetadata.version == "0.1.1") { "No approved binary bridge for this artifact" }
        val codec = PacketHeaderCodec(); val packet = Packet(PacketType.DATA, LinkType.WIFI_LAN, 7u, byteArrayOf(1, 2, 3))
        val actual = codec.decode(codec.encode(packet))
        check(actual != null && actual.type == packet.type && actual.sequence == packet.sequence && actual.payload.contentEquals(packet.payload)) {
            "Approved binary codec self-check failed"
        }
    }

    private fun artifactLoadFailed() =
        availability(emptyList(), PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED")

    private fun availability(features: List<ProvidedService>, code: PluginFailureCode, diagnostic: String) =
        ProtocolAvailability(ApprovedProtocolMetadata.version, ApprovedProtocolMetadata.commit, ApprovedProtocolMetadata.vectors,
            features, PluginFailure(code, diagnostic))

    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("protocol.status"), IProtocolStatus::class.java) { this }
    }
    override fun getSnapshot(): ProtocolAvailability = synchronized(gate) {
        if (active) artifact else availability(emptyList(), PluginFailureCode.Unavailable, "PROTOCOL_PLUGIN_NOT_ACTIVE")
    }
    override fun isCurrentAuthenticated(binding: ProtocolSessionBinding): Boolean = synchronized(gate) {
        active && admission?.isCurrent(binding) == true
    }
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
            throw ProtocolCapabilityUnavailableException(artifact.failure?.diagnostic ?: "APPROVED_PROTOCOL_MISSING_DIRECT_SESSION")
        }
    }
    override suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: java.time.Instant,
        resources: IResourceScope): ProtocolInvitationDocument =
        createInvitation(localPeer, endpoints, expiresAt, ProtocolAuthorizationMode.LongTerm, resources)

    override suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: java.time.Instant,
        mode: ProtocolAuthorizationMode, resources: IResourceScope): ProtocolInvitationDocument {
        currentCoroutineContext().ensureActive()
        return synchronized(gate) {
            if (!active || invitationIssuer == null ||
                artifact.supportedFeatures.none { it.capabilityId.value == "protocol.invitation-preview" }
            ) throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")
            require(localPeer == this.localPeer) { "Invitation requires the owned local identity" }
            invitationIssuer.issue(endpoints, expiresAt, resources, mode)
        }
    }
    override suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage): IProtocolAdmissionLease {
        currentCoroutineContext().ensureActive()
        val (profile, owner) = synchronized(gate) {
            if (!active || admission == null) throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
            checkNotNull(admission) to checkNotNull(instance)
        }
        return profile.admit(binding, usage, owner)
    }
    override suspend fun readInvitation(presentation: String): ProtocolInvitationTarget {
        currentCoroutineContext().ensureActive()
        return synchronized(gate) {
            if (!active || artifact.supportedFeatures.none { it.capabilityId.value == "protocol.invitation-preview" })
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")
            ApprovedProtocolMetadata.previewInvitation(presentation, wallClock())
        }
    }
    override suspend fun release() {
        val profile = synchronized(gate) {
            active = false
            invitationIssuer?.revokeAll()
            admission
        }
        profile?.close()
    }
    class IdentityCrypto internal constructor(
        val publicKey: (ByteArray) -> ByteArray,
        val initialPeerId: (ByteArray) -> ByteArray,
        val sign: (ByteArray, ByteArray) -> ByteArray,
    )

    companion object {
        fun getIntegrationIdentityCrypto(): IdentityCrypto {
            val available = try { ApprovedProtocolMetadata.verifyIntegration() }
            catch (_: LinkageError) { throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED") }
            catch (_: IllegalStateException) { throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED") }
            if (!available) throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
            return ApprovedProtocolMetadata.integrationIdentityCrypto()
        }

        val declaration get() = PluginManifest(PluginId.parse("core.protocol"), "modi.core", "0.1.0", "^0.1.8",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(CapabilityId.parse("protocol.status"), "0.1.0")))
    }
}
