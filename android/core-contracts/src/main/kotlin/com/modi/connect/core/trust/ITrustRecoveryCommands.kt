package com.modi.connect.core.trust

import com.modi.connect.core.channels.IChannelFactory
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.plugins.IHostControl
import java.nio.ByteBuffer
import java.nio.CharBuffer
import java.nio.charset.CodingErrorAction
import java.text.Normalizer
import java.time.Instant
import java.util.Arrays
import java.util.UUID

/** Redacted passphrase container. Never exposes a raw String property or logs secret characters. */
class TrustSecretPassphrase private constructor(private var utf8Bytes: ByteArray?) : AutoCloseable {
    private val gate = Any()

    fun <T> useUtf8Bytes(operation: (ByteArray) -> T): T = synchronized(gate) {
        val current = checkNotNull(utf8Bytes) { "TrustSecretPassphrase has already been closed" }
        val copy = current.copyOf()
        try {
            operation(copy)
        } finally {
            Arrays.fill(copy, 0.toByte())
        }
    }

    override fun toString(): String = "[REDACTED]"

    override fun close() = synchronized(gate) {
        utf8Bytes?.let { Arrays.fill(it, 0.toByte()) }
        utf8Bytes = null
    }

    companion object {
        fun fromChars(passphrase: CharArray): TrustSecretPassphrase {
            require(passphrase.isNotEmpty()) { "Passphrase meets neither minimum length nor non-empty policy." }
            require(passphrase.any { !it.isWhitespace() }) { "Passphrase cannot be whitespace only." }
            val normalized = Normalizer.normalize(CharBuffer.wrap(passphrase), Normalizer.Form.NFC)
            val encoder = Charsets.UTF_8.newEncoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
            val buffer = encoder.encode(CharBuffer.wrap(normalized))
            val utf8 = ByteArray(buffer.remaining())
            buffer.get(utf8)
            if (buffer.hasArray()) Arrays.fill(buffer.array(), 0.toByte())
            if (utf8.size !in 8..512) {
                Arrays.fill(utf8, 0.toByte())
                throw IllegalArgumentException("Passphrase UTF-8 byte length must be between 8 and 512 bytes.")
            }
            return TrustSecretPassphrase(utf8)
        }

        fun fromUtf8(utf8Passphrase: ByteArray): TrustSecretPassphrase {
            require(utf8Passphrase.isNotEmpty()) { "Passphrase cannot be empty." }
            val decoder = Charsets.UTF_8.newDecoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
            val charBuffer = decoder.decode(ByteBuffer.wrap(utf8Passphrase))
            val chars = CharArray(charBuffer.remaining())
            charBuffer.get(chars)
            return try {
                fromChars(chars)
            } finally {
                Arrays.fill(chars, '\u0000')
                if (charBuffer.hasArray()) Arrays.fill(charBuffer.array(), '\u0000')
            }
        }
    }
}

data class TrustConfigurationPeerEntry(
    val peerId: PeerId,
    val identityAlgorithm: Int,
    val publicKeyHex: String,
    val alias: String?,
)

data class TrustConfigurationGrantEntry(
    val peerId: PeerId,
    val issuerPeer: PeerId,
    val revision: Long,
    val permissionDigest: String,
)

/** Portable configuration snapshot. Contains no private keys, temporary 24h grants or traffic keys;
 * importing it never grants domain admin authority. */
data class TrustConfigurationDocumentSnapshot(
    val schemaVersion: Int,
    val sourcePeer: PeerId,
    val sourceRevision: Long,
    val domain: TrustedDomainAnchorSnapshot,
    val peers: List<TrustConfigurationPeerEntry>,
    val grants: List<TrustConfigurationGrantEntry>,
    val revokedPeers: List<PeerId>,
)

/** Public metadata for an encrypted identity recovery bundle; never contains recovery seed bytes. */
data class IdentityRecoveryBundleDescriptor(
    val domainId: String,
    val rootRevision: Long,
    val recoveryRevision: Long,
    val recoveryPublicKeyHex: String,
    val envelopeSha256: String,
)

class ExportedIdentityRecoveryBundle(
    val descriptor: IdentityRecoveryBundleDescriptor,
    encryptedEnvelope: ByteArray,
) {
    private val bytes = encryptedEnvelope.copyOf()
    fun copyEncryptedEnvelope(): ByteArray = bytes.copyOf()
}

/** Diff and conflict inspection result before atomic commit. Known local revocations are preserved. */
data class TrustImportDiffSnapshot(
    val disposition: TrustImportDispositionKind,
    val backupDigest: String?,
    val sourcePeer: PeerId,
    val sourceRevision: Long,
    val pendingReviewPeers: List<PeerId>,
    val preservedLocalRevocations: List<PeerId>,
    val newlyObservedRevocations: List<PeerId>,
    val conflictingPeers: List<PeerId>,
)

data class StagedTrustBackupReceipt(
    val stageId: UUID,
    val expectedLocalRevision: Long,
    val diff: TrustImportDiffSnapshot,
)

data class TrustPreparedRecoveryClaim(
    val instanceHex: String,
    val logicalSessionHex: String,
    val localPeer: PeerId,
    val remotePeer: PeerId,
    val identityAlgorithm: Int,
    val newBoundPublicKeyHex: String,
    val bindingDigestHex: String,
    val mechanismDigestHex: String,
    val authorizationHex: String,
    val grantRevision: Long,
    val grantDeadlineHex: String,
    val permissionDigestHex: String,
)

data class LeaveDomainConfirmationReceipt(
    val confirmationId: UUID,
    val expectedOldDomainId: String,
    val expectedLocalRevision: Long,
)

data class TrustTransferConsentReceipt(
    val consentId: UUID,
    val sessionId: SessionId,
    val kind: TrustTransferPayloadKind,
    val expiresAt: Instant,
)

/** Protected host/trusted-UI trust and recovery commands. Denied to ordinary plugin service publication/acquisition. */
interface ITrustRecoveryCommands : IHostControl {
    fun getSnapshot(): TrustDomainViewSnapshot
    fun subscribe(observer: ITrustSnapshotObserver): AutoCloseable
    fun initializeFirstTrustDomain(): TrustedDomainAnchorSnapshot
    fun dismissBackupReminder(): TrustBackupReminderSnapshot
    fun captureConfigurationSnapshot(): TrustConfigurationDocumentSnapshot
    fun exportConfigurationBackup(passphrase: TrustSecretPassphrase, kdfIterations: Int = 210_000): ByteArray
    fun verifyConfigurationBackup(encryptedEnvelope: ByteArray, passphrase: TrustSecretPassphrase): TrustConfigurationDocumentSnapshot
    fun stageConfigurationBackupImport(encryptedEnvelope: ByteArray, passphrase: TrustSecretPassphrase): StagedTrustBackupReceipt
    fun commitConfigurationBackupImport(staged: StagedTrustBackupReceipt): TrustPendingReviewSnapshot
    fun registerOrRotateRecoveryBundle(passphrase: TrustSecretPassphrase, kdfIterations: Int = 210_000): ExportedIdentityRecoveryBundle
    fun revokeRecoveryCredentials(expectedRecoveryRevision: Long)
    fun authorizeNewBoundKeyWithRecoveryBundle(
        encryptedRecoveryBundle: ByteArray,
        passphrase: TrustSecretPassphrase,
        newBoundDeviceClaim: TrustPreparedRecoveryClaim,
    ): TrustedPeerGrantSnapshot
    fun prepareLeaveOldDomainConfirmation(expectedOldDomainId: String): LeaveDomainConfirmationReceipt
    fun leaveOldDomainAndInitializeNewDomain(confirmation: LeaveDomainConfirmationReceipt): TrustedDomainAnchorSnapshot
    fun authorizeCrossDeviceTransfer(sessionId: SessionId, kind: TrustTransferPayloadKind): TrustTransferConsentReceipt
    suspend fun sendEncryptedBackup(
        channelFactory: IChannelFactory,
        consent: TrustTransferConsentReceipt,
        encryptedEnvelope: ByteArray,
    )
    suspend fun receiveEncryptedBackup(
        channelFactory: IChannelFactory,
        expectedKind: TrustTransferPayloadKind,
        userAcceptedReceive: Boolean,
    ): ByteArray
}
