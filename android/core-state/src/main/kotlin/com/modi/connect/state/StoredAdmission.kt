package com.modi.connect.state

/** Local first-pairing evidence. Durable confirmation does not grant recovery authority. */
data class StoredAdmission(
    val instance: String,
    val logicalSession: String,
    val localPeer: String,
    val remotePeer: String,
    val identityAlgorithm: Int,
    val publicKey: String,
    val bindingDigest: String,
    val mechanismDigest: String,
    val authorization: String,
    val grantRevision: Long,
    val grantDeadline: String,
    val permissionDigest: String,
    val confirmed: Boolean,
    val issuerPeer: String? = null,
    val recoveryRevision: Long? = null,
) {
    internal fun isValid() = instance.isHex(32) && logicalSession.isHex(32) &&
        localPeer.isHex(64) && remotePeer.isHex(64) && localPeer != remotePeer &&
        identityAlgorithm in 1..65535 && publicKey.length in 2..128 &&
        publicKey.length % 2 == 0 && publicKey.isHex(publicKey.length) &&
        bindingDigest.isHex(64) && mechanismDigest.isHex(64) &&
        authorization.isHex(32) && grantRevision > 0 && grantDeadline.isHex(16) &&
        permissionDigest.isHex(64, allowZero = true) &&
        (issuerPeer == null || issuerPeer != localPeer && issuerPeer != remotePeer && issuerPeer.isHex(64)) &&
        (recoveryRevision == null || recoveryRevision > 0 && issuerPeer == null)

    private fun String.isHex(count: Int, allowZero: Boolean = false) =
        length == count && all { it in '0'..'9' || it in 'a'..'f' } && (allowZero || any { it != '0' })
}

/** In-process handle for the host that staged this exact transaction. */
class AdmissionJournalEntry internal constructor(internal val owner: NextCoreStateStore, internal val admission: StoredAdmission,
    internal val issuer: AdmissionJournalEntry?) {
    internal var confirmed = false
}
