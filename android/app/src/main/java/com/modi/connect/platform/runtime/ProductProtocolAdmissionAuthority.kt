package com.modi.connect.platform.runtime

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.protocoladapter.IProtocolAdmissionAuthority
import com.modi.connect.protocoladapter.ProtocolAdmissionEvidence
import com.modi.connect.protocoladapter.ProtocolConfirmedAdmission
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

    override fun resolveReconnect(expectedPeer: PeerId?, logicalSession: String?): ProtocolConfirmedAdmission? {
        if (expectedPeer == null && logicalSession.isNullOrEmpty()) return null
        val current = state.getSnapshot()
        val admissions = current.admissions
        if (current.trustDomain != null || admissions.isNullOrEmpty()) return null
        val matched = admissions.lastOrNull { item ->
            item.confirmed && item.localPeer == current.localPeer && item.remotePeer != current.localPeer &&
                item.identityAlgorithm == 1 && item.publicKey.length == 64 && item.grantRevision > 0 &&
                (expectedPeer == null || item.remotePeer == expectedPeer.value) &&
                (logicalSession == null || item.logicalSession == logicalSession) &&
                current.peers.none { known -> known.id == item.remotePeer && known.policy == RememberedPeerPolicy.Revoked }
        } ?: return null
        return ProtocolConfirmedAdmission(
            matched.logicalSession, PeerId.parse(matched.remotePeer), matched.identityAlgorithm,
            matched.publicKey, matched.authorization, matched.grantRevision, matched.grantDeadline, matched.permissionDigest,
        )
    }

    override fun stageReconnect(admission: ProtocolConfirmedAdmission): (() -> (() -> Boolean))? {
        if (!isReconnectCurrent(admission)) return null
        val isCurrent = { isReconnectCurrentSafe(admission) }
        return {
            check(isReconnectCurrent(admission)) { "Admission confirmation has no live authority" }
            isCurrent
        }
    }

    private fun isReconnectCurrent(admission: ProtocolConfirmedAdmission): Boolean {
        val current = state.getSnapshot()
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

    private fun isReconnectCurrentSafe(admission: ProtocolConfirmedAdmission): Boolean =
        try { isReconnectCurrent(admission) }
        catch (_: IllegalStateException) { false }
}
