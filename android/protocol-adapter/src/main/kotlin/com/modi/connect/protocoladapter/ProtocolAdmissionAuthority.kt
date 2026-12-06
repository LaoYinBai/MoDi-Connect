package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import java.util.UUID

/** Local authority for explicitly confirmed QR/SAS/PAKE admission and authorized reconnect. */
interface IProtocolAdmissionAuthority {
    fun readPublicKey(): ByteArray
    fun sign(publicKey: ByteArray, exactMessage: ByteArray): ByteArray
    fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean
    fun evaluate(verifiedPeer: PeerId): Long?
    fun evaluate(verifiedPeer: PeerId, entry: Int, mode: ProtocolAuthorizationMode): Long? =
        if (entry == 1 && mode == ProtocolAuthorizationMode.LongTerm) evaluate(verifiedPeer) else null
    /** Stages evidence. The returned function commits after joint Ready and returns a live policy check. */
    fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))?
    fun stage(evidence: ProtocolAdmissionEvidence, entry: Int): (() -> (() -> Boolean))? = stage(evidence)
    /** Stages an in-memory fixed-24h temporary authorization, bound at joint Ready. */
    fun stageTemporary(
        evidence: ProtocolAdmissionEvidence,
        entry: Int,
        bindLifetime: (() -> Boolean, () -> Long?) -> Unit,
    ): (() -> Unit)? = null
    /** Resolves a confirmed durable admission for authorized recovery without re-scanning QR. */
    fun resolveReconnect(expectedPeer: PeerId?, logicalSession: String? = null): ProtocolConfirmedAdmission? = null
    fun resolveReconnect(
        expectedPeer: PeerId?,
        logicalSession: String?,
        requiredMode: ProtocolAuthorizationMode?,
    ): ProtocolConfirmedAdmission? =
        if (requiredMode == null || requiredMode == ProtocolAuthorizationMode.LongTerm) resolveReconnect(expectedPeer, logicalSession)
        else null
    /** Verifies and binds live revocation tracking to an existing confirmed durable admission. */
    fun stageReconnect(admission: ProtocolConfirmedAdmission): (() -> (() -> Boolean))? = null
    /** Stamps/re-binds the fixed 24-hour temporary deadline on verified reconnect without extending an existing cutoff. */
    fun stageTemporaryReconnect(
        admission: ProtocolConfirmedAdmission,
        nowUs: () -> Long,
        bindLifetime: (() -> Boolean, () -> Long?) -> Unit,
    ): (() -> Unit)? = null
    /** Resolves an active local PAKE verification window matching the exact registration and allowed mode. */
    fun resolvePakeVerifier(registrationId: String, mode: ProtocolAuthorizationMode): ProtocolPakeVerifierBinding? = null
    fun registerSasPrompt(proposal: ProtocolSasConfirmationProposal) {}
    fun removeSasPrompt(promptId: UUID) {}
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
    val mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm,
)

data class ProtocolInvitationUse(
    val id: String,
    val verifiedPeer: PeerId,
    val attempt: String,
    val bindingDigest: String,
    val expiresAtUnixSeconds: Long,
    val mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm,
)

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

data class ProtocolPakeUse(
    val verifiedPeer: PeerId,
    val registrationId: String,
    val attempt: String,
    val bindingDigest: String,
)

class ProtocolPakeVerifierBinding(
    parameters: ByteArray,
    val allowedMode: ProtocolAuthorizationMode,
    val tryBorrowVerifier: (ProtocolPakeUse, String, (ByteArray) -> Unit) -> Boolean,
) {
    private val rawParameters = parameters.copyOf()
    fun copyParameters(): ByteArray = rawParameters.copyOf()
}

class ProtocolSasConfirmationProposal(
    val promptId: UUID,
    val verifiedPeer: PeerId,
    val digits: Triple<Int, Int, Int>,
    val mode: ProtocolAuthorizationMode,
    val incoming: Boolean,
    val respond: suspend (Boolean) -> Boolean,
)

internal interface ProtocolIntegrationAdmission {
    suspend fun admit(binding: com.modi.connect.core.protocols.ProtocolAdmissionBinding,
        usage: com.modi.connect.core.protocols.IProtocolAdmissionUsage,
        owner: com.modi.connect.core.plugins.PluginInstanceId): com.modi.connect.core.protocols.IProtocolAdmissionLease

    fun isCurrent(binding: com.modi.connect.core.protocols.ProtocolSessionBinding): Boolean
    suspend fun close()
}
