package com.modi.connect.platform.runtime

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.protocoladapter.IProtocolAdmissionAuthority
import com.modi.connect.protocoladapter.ProtocolAdmissionEvidence
import com.modi.connect.protocoladapter.ProtocolInvitationUse
import com.modi.connect.state.NextCoreStateStore
import com.modi.connect.state.ProtectedLocalIdentity
import com.modi.connect.state.QrInvitationUse
import com.modi.connect.state.RememberedPeerPolicy
import com.modi.connect.state.StoredAdmission

internal class ProductProtocolAdmissionAuthority(
    private val state: NextCoreStateStore,
    private val identity: ProtectedLocalIdentity,
) : IProtocolAdmissionAuthority {
    override fun readPublicKey() = identity.readPublicKey()
    override fun sign(publicKey: ByteArray, exactMessage: ByteArray) = identity.sign(publicKey, exactMessage)

    override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean =
        evaluate(use.verifiedPeer) != null && state.tryConsumeQrInvitation(
            QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, 1, use.expiresAtUnixSeconds),
            nowUnixSeconds,
        )

    override fun evaluate(verifiedPeer: PeerId): Long? {
        val current = state.getSnapshot()
        if (current.trustDomain != null ||
            current.peers.any { it.id == verifiedPeer.value && it.policy == RememberedPeerPolicy.Revoked }
        ) return null
        return current.revision.coerceAtLeast(1)
    }

    override fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))? {
        if (evaluate(evidence.verifiedPeer) == null) return null
        val pending = state.stageLongTermAdmission(StoredAdmission(
            evidence.instance, evidence.logicalSession, evidence.localPeer.value, evidence.verifiedPeer.value,
            evidence.identityAlgorithm, evidence.publicKey, evidence.bindingDigest, evidence.mechanismDigest,
            evidence.authorization, evidence.revision, evidence.deadline, evidence.permissionDigest, false,
        ))
        val isCurrent = { state.isCurrentConfirmedAdmission(pending) }
        return {
            state.confirmLongTermAdmission(pending)
            isCurrent
        }
    }
}
