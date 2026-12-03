package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId

/** Local authority for an explicitly confirmed QR connection. */
interface IProtocolAdmissionAuthority {
    fun readPublicKey(): ByteArray
    fun sign(publicKey: ByteArray, exactMessage: ByteArray): ByteArray
    fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean
    fun evaluate(verifiedPeer: PeerId): Long?
    /** Stages evidence. The returned function commits after joint Ready and returns a live policy check. */
    fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))?
}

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
