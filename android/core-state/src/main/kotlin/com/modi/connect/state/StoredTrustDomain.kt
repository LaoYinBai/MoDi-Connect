package com.modi.connect.state

import java.util.UUID

/** The local domain's first authority anchor. No secret or live permissions are stored here. */
data class StoredTrustDomain(val id: UUID, val authorityPeer: String, val publicKey: String, val rootRevision: Long) {
    internal fun isValid(devicePeer: String): Boolean = id != UUID(0, 0) && rootRevision == 1L &&
        authorityPeer != devicePeer && isKey(authorityPeer) && isKey(publicKey)

    private fun isKey(value: String) = value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' } &&
        value.any { it != '0' }
}
