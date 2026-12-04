package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId

/** Local authority for explicitly confirmed QR admission and durable authorized reconnect. */
interface IProtocolAdmissionAuthority {
    fun readPublicKey(): ByteArray
    fun sign(publicKey: ByteArray, exactMessage: ByteArray): ByteArray
    fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean
    fun evaluate(verifiedPeer: PeerId): Long?
    /** Stages evidence. The returned function commits after joint Ready and returns a live policy check. */
    fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))?
    /** Resolves a confirmed durable admission for authorized recovery without re-scanning QR. */
    fun resolveReconnect(expectedPeer: PeerId?, logicalSession: String? = null): ProtocolConfirmedAdmission? = null
    /** Verifies and binds live revocation tracking to an existing confirmed durable admission. */
    fun stageReconnect(admission: ProtocolConfirmedAdmission): (() -> (() -> Boolean))? = null
}

data class ProtocolConfirmedAdmission(
    val logicalSession: String,
    val verifiedPeer: PeerId,
    val identityAlgorithm: Int,
    val publicKey: String,
    val authorization: String,
    val revision: Long,
    val deadline: String,
    val permissionDigest: String,
)

data class ProtocolInvitationUse(val id: String, val verifiedPeer: PeerId, val attempt: String,
    val bindingDigest: String, val expiresAtUnixSeconds: Long)

data class ProtocolAdmissionEvidence(
    val instance: String,
    val logicalSession: String,
    val localPeer: PeerId,
    val verifiedPeer: PeerId,
    val identityAlgorithm: Int,
    val publicKey: String,
    val bindingDigest: String,
    val mechanismDigest: String,
    val authorization: String,
    val revision: Long,
    val deadline: String,
    val permissionDigest: String,
)

internal interface ProtocolIntegrationAdmission {
    suspend fun admit(binding: com.modi.connect.core.protocols.ProtocolAdmissionBinding,
        usage: com.modi.connect.core.protocols.IProtocolAdmissionUsage,
        owner: com.modi.connect.core.plugins.PluginInstanceId): com.modi.connect.core.protocols.IProtocolAdmissionLease

    fun isCurrent(binding: com.modi.connect.core.protocols.ProtocolSessionBinding): Boolean
    suspend fun close()
}
