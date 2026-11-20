package com.modi.connect.state

import java.nio.ByteBuffer
import java.nio.ByteOrder

/** A local trust-root attestation of a recovery key or its revocation. */
data class StoredRecoveryAuthority(val revision: Long, val publicKey: String?, val rootSignature: String) {
    internal fun isValid() = revision > 0 && (publicKey == null || StoredTrustDomain.isFingerprint(publicKey)) &&
        rootSignature.length == 128 && rootSignature.all { it in '0'..'9' || it in 'a'..'f' }

    internal companion object {
        fun message(domain: StoredTrustDomain, localPeer: String, revision: Long, publicKey: String?,
            stateRevision: Long? = null): ByteArray {
            val label = (if (stateRevision != null) "MoDi.NextCore2.RecoveryPossession.1"
                else "MoDi.NextCore2.RecoveryRegistration.1").encodeToByteArray()
            val key = publicKey?.let(::decode)
            val output = ByteBuffer.allocate(label.size + 113 + (key?.size ?: 0) + if (stateRevision != null) 8 else 0)
                .order(ByteOrder.LITTLE_ENDIAN)
            output.put(label).put(decode(domain.id)).putLong(domain.rootRevision).put(domain.authorityKey())
                .put(decode(localPeer)).putLong(revision).put(if (key == null) 0 else 1)
            key?.let { output.put(it) }
            stateRevision?.let { output.putLong(it) }
            return output.array()
        }

        fun decode(hex: String) = ByteArray(hex.length / 2) { index ->
            hex.substring(index * 2, index * 2 + 2).toInt(16).toByte()
        }

        fun enrollmentMessage(domain: StoredTrustDomain, admission: StoredAdmission, revision: Long): ByteArray =
            "MoDi.NextCore2.RecoveryEnrollment.1".encodeToByteArray() +
                ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN).putLong(revision).array() +
                domain.enrollmentMessage(admission)
    }
}
