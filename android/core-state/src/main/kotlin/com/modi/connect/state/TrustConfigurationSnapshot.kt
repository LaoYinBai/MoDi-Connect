package com.modi.connect.state

/** Current capture and recovery capabilities of this protected profile. */
enum class TrustBackupAvailability { Unavailable, ConfigurationOnly }

data class TrustConfigurationPeer(val peerId: String, val identityAlgorithm: Int, val publicKey: String, val alias: String?)

data class TrustConfigurationGrant(val peerId: String, val issuerPeer: String, val revision: Long, val permissionDigest: String)

/** Local configuration evidence. Importing these records cannot establish a live identity or grant. */
data class TrustConfigurationSnapshot(val schemaVersion: Int, val sourcePeer: String, val sourceRevision: Long,
    val domain: StoredTrustDomain, val peers: List<TrustConfigurationPeer>, val grants: List<TrustConfigurationGrant>,
    val revokedPeers: List<String>)

enum class TrustImportDisposition { ForeignDomain, StaleSource, PendingVerification }

data class TrustImportPreview(val disposition: TrustImportDisposition, val pendingPeers: List<String>,
    val blockedRevokedPeers: List<String>)

/** Evidence awaiting review. The authenticated backup stays with the user. */
data class PendingTrustConfigurationImport(val backupDigest: String, val sourcePeer: String,
    val sourceRevision: Long, val pendingPeers: List<String>)

class StagedTrustConfigurationImport internal constructor(internal val owner: NextCoreStateStore,
    internal val revision: Long, internal val receipt: PendingTrustConfigurationImport, val preview: TrustImportPreview)
