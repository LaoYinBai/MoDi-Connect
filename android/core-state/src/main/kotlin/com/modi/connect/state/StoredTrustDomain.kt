package com.modi.connect.state

import java.nio.ByteBuffer
import java.nio.ByteOrder

/** The local domain's first authority anchor. No secret or live permissions are stored here. */
data class StoredTrustDomain(val id: String, val authorityPeer: String, val publicKey: String, val rootRevision: Long) {
    internal fun isValid(devicePeer: String): Boolean = isFingerprint(id) && rootRevision == 1L &&
        authorityPeer != devicePeer && isFingerprint(authorityPeer) && isFingerprint(publicKey)

    internal fun enrollmentMessage(admission: StoredAdmission): ByteArray {
        val label = "MoDi.NextCore2.DomainEnrollment.1".encodeToByteArray()
        val output = ByteBuffer.allocate(label.size + 330).put(label).put(decode(id))
        output.order(ByteOrder.LITTLE_ENDIAN).putLong(rootRevision).put(decode(authorityPeer))
            .put(decode(admission.instance)).put(decode(admission.logicalSession)).put(decode(admission.localPeer))
            .put(decode(admission.remotePeer)).putShort(admission.identityAlgorithm.toShort()).put(decode(admission.publicKey))
            .put(decode(admission.bindingDigest)).put(decode(admission.mechanismDigest)).put(decode(admission.authorization))
            .putLong(admission.grantRevision).put(decode(admission.grantDeadline)).put(decode(admission.permissionDigest))
        check(!output.hasRemaining())
        return output.array()
    }

    internal fun authorityKey(): ByteArray = decode(publicKey)

    internal fun delegationMessage(admission: StoredAdmission, issuerKey: ByteArray): ByteArray =
        "MoDi.NextCore2.DomainDelegation.1".encodeToByteArray() + issuerKey + enrollmentMessage(admission)

    private fun decode(hex: String): ByteArray = ByteArray(hex.length / 2) { index ->
        hex.substring(index * 2, index * 2 + 2).toInt(16).toByte()
    }

    internal companion object {
        fun isFingerprint(value: String) = value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' } && value.any { it != '0' }
    }
}
