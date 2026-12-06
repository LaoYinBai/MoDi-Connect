package com.modi.connect.core.peers

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.plugins.ConnectionId
import com.modi.connect.core.plugins.IHostControl
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.core.protocols.ProtocolSessionSnapshot
import com.modi.connect.core.protocols.ProtocolVerifiedPathSnapshot
import java.nio.CharBuffer
import java.nio.charset.CodingErrorAction
import java.text.Normalizer
import java.util.Arrays
import java.util.UUID

enum class PairingEntryKind {
    QrInvitation,
    SasConfirmation,
    PakeCode,
    AuthorizedRecovery,
}

/** Redacted PAKE device/pairing code container. Never exposes a raw String property or logs secret characters. */
class PakeSecretCode private constructor(private var secretBytes: ByteArray?) : AutoCloseable {
    private val gate = Any()

    fun <T> useBytes(operation: (ByteArray) -> T): T = synchronized(gate) {
        val current = checkNotNull(secretBytes) { "PakeSecretCode has already been closed" }
        val copy = current.copyOf()
        try {
            operation(copy)
        } finally {
            Arrays.fill(copy, 0.toByte())
        }
    }

    override fun toString(): String = "[REDACTED]"

    override fun close() = synchronized(gate) {
        secretBytes?.let { Arrays.fill(it, 0.toByte()) }
        secretBytes = null
    }

    companion object {
        fun fromChars(code: CharArray): PakeSecretCode {
            require(code.isNotEmpty()) { "PAKE code cannot be empty." }
            require(code.any { !it.isWhitespace() }) { "PAKE code cannot be whitespace only." }
            val normalized = Normalizer.normalize(CharBuffer.wrap(code), Normalizer.Form.NFC)
            val encoder = Charsets.UTF_8.newEncoder()
                .onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT)
            val buffer = encoder.encode(CharBuffer.wrap(normalized))
            val utf8 = ByteArray(buffer.remaining())
            buffer.get(utf8)
            if (buffer.hasArray()) Arrays.fill(buffer.array(), 0.toByte())
            if (utf8.size !in 1..512) {
                Arrays.fill(utf8, 0.toByte())
                throw IllegalArgumentException("PAKE code UTF-8 byte length must be between 1 and 512 bytes.")
            }
            return PakeSecretCode(utf8)
        }

        fun fromBytes(codeBytes: ByteArray): PakeSecretCode {
            require(codeBytes.size in 1..512) { "PAKE code byte length must be between 1 and 512 bytes." }
            return PakeSecretCode(codeBytes.copyOf())
        }
    }
}

/** Redacted 97-byte PAKE verifier record container. Never exposes raw verifier material in logs or strings. */
class PakeVerifierSecret private constructor(private var recordBytes: ByteArray?) : AutoCloseable {
    private val gate = Any()

    fun <T> useRecordBytes(operation: (ByteArray) -> T): T = synchronized(gate) {
        val current = checkNotNull(recordBytes) { "PakeVerifierSecret has already been closed" }
        val copy = current.copyOf()
        try {
            operation(copy)
        } finally {
            Arrays.fill(copy, 0.toByte())
        }
    }

    override fun toString(): String = "[REDACTED]"

    override fun close() = synchronized(gate) {
        recordBytes?.let { Arrays.fill(it, 0.toByte()) }
        recordBytes = null
    }

    companion object {
        const val VERIFIER_RECORD_BYTES: Int = 97

        fun fromRecordBytes(verifierRecord: ByteArray): PakeVerifierSecret {
            require(verifierRecord.size == VERIFIER_RECORD_BYTES && verifierRecord.any { it != 0.toByte() }) {
                "PAKE verifier record must be exactly 97 non-zero bytes."
            }
            return PakeVerifierSecret(verifierRecord.copyOf())
        }
    }
}

data class SasConfirmationPromptSnapshot(
    val promptId: UUID,
    val verifiedPeer: PeerId,
    val verificationDigits: String,
    val firstGroup: Int,
    val secondGroup: Int,
    val thirdGroup: Int,
    val authorizationMode: ProtocolAuthorizationMode,
    val incoming: Boolean,
    val localConfirmed: Boolean,
)

data class PakeVerificationWindowSnapshot(
    val registrationId: String,
    val windowId: String,
    val allowedMode: ProtocolAuthorizationMode,
    val expiresUnixSeconds: Long,
    val maxAttempts: Int,
)

data class TemporaryPeerAuthorizationSnapshot(
    val peerId: PeerId,
    val logicalSessionId: SessionId,
    val isActive: Boolean,
    val reconnectWindowStarted: Boolean,
    val deadlineMonotonicUs: Long?,
    val remainingMicroseconds: Long?,
)

data class SessionAuthorizationProjectionSnapshot(
    val sessionId: SessionId,
    val peerId: PeerId,
    val phase: ProtocolSessionPhase,
    val authorizationMode: ProtocolAuthorizationMode?,
    val temporaryDeadlineMonotonicUs: Long?,
    val activePaths: List<ProtocolVerifiedPathSnapshot>,
)

data class PairingAdmissionSnapshot(
    val selectedMode: ProtocolAuthorizationMode,
    val pendingSasPrompts: List<SasConfirmationPromptSnapshot>,
    val activePakeWindows: List<PakeVerificationWindowSnapshot>,
    val temporaryAuthorizations: List<TemporaryPeerAuthorizationSnapshot>,
    val sessionAuthorizations: List<SessionAuthorizationProjectionSnapshot>,
)

/** Public UI/consumer commands for three-entry pairing (QR / SAS / PAKE), LongTerm vs fixed-24h Temporary
 * authorization mode selection, and authenticated multi-Path attachment/correlation. */
interface IPairingAdmissionCommands : IHostControl {
    fun getSnapshot(): PairingAdmissionSnapshot
    fun setSelectedMode(mode: ProtocolAuthorizationMode)
    suspend fun createInvitationWithMode(
        providers: List<TransportProviderId>,
        mode: ProtocolAuthorizationMode,
    ): IPeerInvitationLease
    suspend fun connectSasObservation(
        observation: UUID,
        mode: ProtocolAuthorizationMode,
    ): ProtocolSessionSnapshot
    suspend fun confirmSas(promptId: UUID): Boolean
    suspend fun rejectSas(promptId: UUID): Boolean
    fun provisionPakeVerifier(parameters: ByteArray, verifierRecord: PakeVerifierSecret)
    fun openPakeWindow(
        registrationId: String,
        allowedMode: ProtocolAuthorizationMode,
        durationSeconds: Int,
        maxAttempts: Int,
    ): PakeVerificationWindowSnapshot
    suspend fun connectPakeObservation(
        observation: UUID,
        parameters: ByteArray,
        code: PakeSecretCode,
        mode: ProtocolAuthorizationMode,
    ): ProtocolSessionSnapshot
    suspend fun attachSessionPath(session: SessionId, observation: UUID): ProtocolVerifiedPathSnapshot
    suspend fun acceptSessionPath(session: SessionId, provider: TransportProviderId): ProtocolVerifiedPathSnapshot
    suspend fun detachSessionPath(session: SessionId, connectionId: ConnectionId): Boolean
    suspend fun disconnectSession(session: SessionId): Boolean
}
