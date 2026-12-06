package com.modi.connect.platform.admission

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.peers.*
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.protocoladapter.*
import com.modi.connect.state.*
import java.io.IOException
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.Instant
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong
import javax.crypto.Cipher
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

class ProductProtocolAdmissionAuthority(
    private val state: NextCoreStateStore,
    private val identity: ProtectedLocalIdentity,
    private val monotonicClockUs: () -> Long = { maxOf(1L, System.nanoTime() / 1_000L) },
    private val wallClock: () -> Instant = Instant::now,
    protect: ((ByteArray) -> ByteArray)? = null,
    unprotect: ((ByteArray) -> ByteArray)? = null,
) : IProtocolAdmissionAuthority {
    private class SasPromptEntry(
        val proposal: ProtocolSasConfirmationProposal,
        val verificationDigits: String,
    ) {
        @Volatile var localConfirmed: Boolean = false
    }

    private data class PakeWindowEntry(
        val registrationId: String,
        val windowId: String,
        val allowedMode: ProtocolAuthorizationMode,
        val expiresUnixSeconds: Long,
        val maxAttempts: Int,
        val parameters: ByteArray,
    )

    private class TemporaryEntry(
        val logicalSession: String,
        val logicalSessionId: SessionId,
        val verifiedPeer: PeerId,
        val identityAlgorithm: Int,
        val publicKey: String,
        val authorization: String,
        val revision: Long,
        val permissionDigest: String,
        val window: TemporaryAuthorization,
    ) {
        val reconnectGeneration = AtomicLong(0L)
    }

    private val gate = Any()
    private val protectFn: (ByteArray) -> ByteArray
    private val unprotectFn: (ByteArray) -> ByteArray
    private val sasPrompts = LinkedHashMap<UUID, SasPromptEntry>()
    private val pakeParameters = LinkedHashMap<String, ByteArray>()
    private val pakeWindows = LinkedHashMap<String, PakeWindowEntry>()
    private val temporaryByPeer = LinkedHashMap<PeerId, TemporaryEntry>()
    private var selectedModeField = ProtocolAuthorizationMode.LongTerm

    init {
        if (protect != null && unprotect != null) {
            protectFn = protect
            unprotectFn = unprotect
        } else {
            val rawKey = ByteArray(32).also(SecureRandom()::nextBytes)
            val secretKey: SecretKey = SecretKeySpec(rawKey, "AES")
            rawKey.fill(0)
            protectFn = { plain -> sealEphemeral(secretKey, plain) }
            unprotectFn = { wrapped -> openEphemeral(secretKey, wrapped) }
        }
    }

    companion object {
        private fun sealEphemeral(key: SecretKey, plain: ByteArray): ByteArray {
            val iv = ByteArray(12).also(SecureRandom()::nextBytes)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.ENCRYPT_MODE, key, GCMParameterSpec(128, iv))
            return iv + cipher.doFinal(plain)
        }

        private fun openEphemeral(key: SecretKey, wrapped: ByteArray): ByteArray {
            if (wrapped.size < 29) throw IOException("Invalid protected PAKE verifier payload")
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, wrapped.copyOfRange(0, 12)))
            return cipher.doFinal(wrapped.copyOfRange(12, wrapped.size))
        }

        private fun hex(bytes: ByteArray): String =
            bytes.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
    }

    val selectedMode: ProtocolAuthorizationMode
        get() = synchronized(gate) { selectedModeField }

    fun setSelectedMode(mode: ProtocolAuthorizationMode) = synchronized(gate) {
        selectedModeField = mode
    }

    override fun readPublicKey(): ByteArray = identity.readPublicKey()
    override fun sign(publicKey: ByteArray, exactMessage: ByteArray): ByteArray = identity.sign(publicKey, exactMessage)

    override fun consumeInvitation(use: ProtocolInvitationUse, nowUnixSeconds: Long): Boolean {
        val modeByte: Byte = if (use.mode == ProtocolAuthorizationMode.Temporary) 2 else 1
        return evaluate(use.verifiedPeer, 1, use.mode) != null &&
            state.tryConsumeQrInvitation(
                QrInvitationUse(use.id, use.verifiedPeer.value, use.attempt, use.bindingDigest, modeByte, use.expiresAtUnixSeconds),
                nowUnixSeconds,
            )
    }

    override fun evaluate(verifiedPeer: PeerId): Long? =
        evaluate(verifiedPeer, 1, ProtocolAuthorizationMode.LongTerm)

    override fun evaluate(verifiedPeer: PeerId, entry: Int, mode: ProtocolAuthorizationMode): Long? {
        val current = state.getSnapshot()
        if (verifiedPeer.value == current.localPeer ||
            current.peers.any { it.id == verifiedPeer.value && it.policy == RememberedPeerPolicy.Revoked }
        ) return null

        return when (mode) {
            ProtocolAuthorizationMode.LongTerm -> {
                // MP02-P15.2: An already domain-owned device NEVER grants LongTerm/isAdmin/domain enrollment via unpaired/fixed-code entries.
                if (current.trustDomain != null) return null
                synchronized(gate) {
                    val temp = temporaryByPeer[verifiedPeer]
                    if (temp != null && temp.window.isActive && entry == 4) return null
                }
                current.revision.coerceAtLeast(1L)
            }
            ProtocolAuthorizationMode.Temporary -> {
                if (entry == 4) {
                    synchronized(gate) {
                        val temp = temporaryByPeer[verifiedPeer]
                        if (temp == null || !temp.window.isActive) return null
                    }
                } else {
                    if (current.admissions?.any { it.confirmed && it.localPeer == current.localPeer && it.remotePeer == verifiedPeer.value } == true) {
                        return null
                    }
                }
                current.revision.coerceAtLeast(1L)
            }
        }
    }

    override fun stage(evidence: ProtocolAdmissionEvidence): (() -> (() -> Boolean))? = stage(evidence, 1)

    override fun stage(evidence: ProtocolAdmissionEvidence, entry: Int): (() -> (() -> Boolean))? {
        if (evaluate(evidence.verifiedPeer, entry, ProtocolAuthorizationMode.LongTerm) == null) return null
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

    override fun stageTemporary(
        evidence: ProtocolAdmissionEvidence,
        entry: Int,
        bindLifetime: (() -> Boolean, () -> Long?) -> Unit,
    ): (() -> Unit)? {
        if (evaluate(evidence.verifiedPeer, entry, ProtocolAuthorizationMode.Temporary) == null) return null
        val logicalSessionId = SessionId.parse(evidence.logicalSession)
        return {
            check(evaluate(evidence.verifiedPeer, entry, ProtocolAuthorizationMode.Temporary) != null) {
                "Temporary admission policy rejected commit"
            }
            val record = synchronized(gate) {
                temporaryByPeer[evidence.verifiedPeer]?.window?.revoke()
                val window = TemporaryAuthorization(evidence.verifiedPeer, logicalSessionId, monotonicClockUs)
                TemporaryEntry(
                    evidence.logicalSession,
                    logicalSessionId,
                    evidence.verifiedPeer,
                    evidence.identityAlgorithm,
                    evidence.publicKey,
                    evidence.authorization,
                    evidence.revision,
                    evidence.permissionDigest,
                    window,
                ).also { temporaryByPeer[evidence.verifiedPeer] = it }
            }
            bindLifetime({ isTemporaryCurrentSafe(record) }, { record.window.deadlineUs })
        }
    }

    override fun resolveReconnect(expectedPeer: PeerId?, logicalSession: String?): ProtocolConfirmedAdmission? =
        resolveReconnect(expectedPeer, logicalSession, null)

    override fun resolveReconnect(
        expectedPeer: PeerId?,
        logicalSession: String?,
        requiredMode: ProtocolAuthorizationMode?,
    ): ProtocolConfirmedAdmission? {
        if (expectedPeer == null && logicalSession.isNullOrEmpty()) return null
        val current = state.getSnapshot()

        if (requiredMode == null || requiredMode == ProtocolAuthorizationMode.LongTerm) {
            val admissions = current.admissions
            if (current.trustDomain == null && !admissions.isNullOrEmpty()) {
                val matched = admissions.lastOrNull { item ->
                    item.confirmed && item.localPeer == current.localPeer && item.remotePeer != current.localPeer &&
                        item.identityAlgorithm == 1 && item.publicKey.length == 64 && item.grantRevision > 0 &&
                        (expectedPeer == null || item.remotePeer == expectedPeer.value) &&
                        (logicalSession == null || item.logicalSession == logicalSession) &&
                        current.peers.none { known -> known.id == item.remotePeer && known.policy == RememberedPeerPolicy.Revoked }
                }
                if (matched != null) {
                    return ProtocolConfirmedAdmission(
                        matched.logicalSession,
                        PeerId.parse(matched.remotePeer),
                        matched.identityAlgorithm,
                        matched.publicKey,
                        matched.authorization,
                        matched.grantRevision,
                        matched.grantDeadline,
                        matched.permissionDigest,
                        ProtocolAuthorizationMode.LongTerm,
                    )
                }
            }
        }

        if (requiredMode == null || requiredMode == ProtocolAuthorizationMode.Temporary) {
            synchronized(gate) {
                val temp = when {
                    expectedPeer != null -> temporaryByPeer[expectedPeer]
                    logicalSession != null -> temporaryByPeer.values.firstOrNull { it.logicalSession == logicalSession }
                    else -> null
                }
                if (temp != null &&
                    (logicalSession == null || temp.logicalSession == logicalSession) &&
                    isTemporaryCurrent(temp, current)
                ) {
                    val deadlineHex = temp.window.deadlineUs?.toULong()?.toString(16)?.padStart(16, '0') ?: "ffffffffffffffff"
                    return ProtocolConfirmedAdmission(
                        temp.logicalSession,
                        temp.verifiedPeer,
                        temp.identityAlgorithm,
                        temp.publicKey,
                        temp.authorization,
                        temp.revision,
                        deadlineHex,
                        temp.permissionDigest,
                        ProtocolAuthorizationMode.Temporary,
                    )
                }
            }
        }

        return null
    }

    override fun stageReconnect(admission: ProtocolConfirmedAdmission): (() -> (() -> Boolean))? {
        if (admission.mode != ProtocolAuthorizationMode.LongTerm || !isReconnectCurrent(admission)) return null
        val isCurrent = { isReconnectCurrentSafe(admission) }
        return {
            check(isReconnectCurrent(admission)) { "Admission confirmation has no live authority" }
            isCurrent
        }
    }

    override fun stageTemporaryReconnect(
        admission: ProtocolConfirmedAdmission,
        nowUs: () -> Long,
        bindLifetime: (() -> Boolean, () -> Long?) -> Unit,
    ): (() -> Unit)? {
        if (admission.mode != ProtocolAuthorizationMode.Temporary) return null
        val entry = synchronized(gate) {
            temporaryByPeer[admission.verifiedPeer]?.takeIf {
                it.logicalSession == admission.logicalSession &&
                    it.authorization == admission.authorization &&
                    it.publicKey == admission.publicKey &&
                    it.revision == admission.revision &&
                    isTemporaryCurrentSafe(it)
            }
        } ?: return null

        return {
            val generation = entry.reconnectGeneration.incrementAndGet()
            val completedAt = nowUs()
            if (!isTemporaryCurrentSafe(entry) ||
                !entry.window.recordVerifiedReconnect(entry.verifiedPeer, entry.logicalSessionId, generation, completedAt)
            ) {
                entry.window.revoke()
                throw IllegalStateException("Temporary authorization is no longer active")
            }
            bindLifetime({ isTemporaryCurrentSafe(entry) }, { entry.window.deadlineUs })
        }
    }

    fun provisionPakeVerifier(parameters: ByteArray, verifierRecord: PakeVerifierSecret) {
        require(parameters.size in 46..301 && parameters.copyOfRange(0, 16).any { it != 0.toByte() }) {
            "Invalid PAKE registration parameters"
        }
        val paramCopy = parameters.copyOf()
        val registration = hex(paramCopy.copyOfRange(0, 16))
        val digest = hex(MessageDigest.getInstance("SHA-256").digest(paramCopy))
        verifierRecord.useRecordBytes { record ->
            state.storePakeVerifierRecord(registration, digest, record, protectFn)
        }
        synchronized(gate) { pakeParameters[registration] = paramCopy }
    }

    fun openPakeWindow(
        registrationId: String,
        allowedMode: ProtocolAuthorizationMode,
        durationSeconds: Int,
        maxAttempts: Int,
    ): PakeVerificationWindowSnapshot {
        require(durationSeconds in 1..900) { "Invalid PAKE verification duration" }
        require(maxAttempts in 1..5) { "Invalid PAKE max attempts" }
        if (allowedMode == ProtocolAuthorizationMode.LongTerm && state.getSnapshot().trustDomain != null) {
            throw IllegalStateException("An already domain-owned device cannot open a LongTerm PAKE enrollment window.")
        }
        val parameters = synchronized(gate) {
            pakeParameters[registrationId]?.copyOf()
                ?: throw IllegalStateException("PAKE verifier parameters have not been provisioned for this registration.")
        }
        val nowSec = wallClock().epochSecond
        val expiresSec = Math.addExact(nowSec, durationSeconds.toLong())
        val windowId = state.beginPakeVerification(registrationId, nowSec, expiresSec, maxAttempts)
        val entry = PakeWindowEntry(registrationId, windowId, allowedMode, expiresSec, maxAttempts, parameters)
        synchronized(gate) { pakeWindows[registrationId] = entry }
        return PakeVerificationWindowSnapshot(registrationId, windowId, allowedMode, expiresSec, maxAttempts)
    }

    override fun resolvePakeVerifier(registrationId: String, mode: ProtocolAuthorizationMode): ProtocolPakeVerifierBinding? {
        if (mode == ProtocolAuthorizationMode.LongTerm && state.getSnapshot().trustDomain != null) return null
        val window = synchronized(gate) { pakeWindows[registrationId] } ?: return null
        val nowSec = wallClock().epochSecond
        if (window.allowedMode != mode || nowSec >= window.expiresUnixSeconds) return null
        return ProtocolPakeVerifierBinding(
            window.parameters,
            window.allowedMode,
        ) { request, parametersDigest, use ->
            evaluate(request.verifiedPeer, 3, mode) != null &&
                state.withPakeVerifierRecord(
                    request.registrationId,
                    parametersDigest,
                    window.windowId,
                    request.attempt,
                    wallClock().epochSecond,
                    unprotectFn,
                    use,
                )
        }
    }

    override fun registerSasPrompt(proposal: ProtocolSasConfirmationProposal) {
        val formatted = "%04d-%04d-%04d".format(proposal.digits.first, proposal.digits.second, proposal.digits.third)
        synchronized(gate) {
            if (sasPrompts.size >= 64) sasPrompts.clear()
            sasPrompts[proposal.promptId] = SasPromptEntry(proposal, formatted)
        }
    }

    override fun removeSasPrompt(promptId: UUID) {
        synchronized(gate) { sasPrompts.remove(promptId) }
    }

    suspend fun respondSas(promptId: UUID, accept: Boolean): Boolean {
        val entry = synchronized(gate) {
            val found = sasPrompts[promptId] ?: return false
            if (accept) found.localConfirmed = true else sasPrompts.remove(promptId)
            found
        }
        return entry.proposal.respond(accept)
    }

    fun revokeTemporaryPeer(peer: PeerId) {
        synchronized(gate) {
            temporaryByPeer.remove(peer)?.window?.revoke()
        }
    }

    fun captureSnapshot(sessions: List<SessionAuthorizationProjectionSnapshot>): PairingAdmissionSnapshot {
        val nowUs = monotonicClockUs()
        val nowSec = wallClock().epochSecond
        val stateSnapshot = runCatching { state.getSnapshot() }.getOrNull()

        return synchronized(gate) {
            val prompts = sasPrompts.values.map { item ->
                SasConfirmationPromptSnapshot(
                    promptId = item.proposal.promptId,
                    verifiedPeer = item.proposal.verifiedPeer,
                    verificationDigits = item.verificationDigits,
                    firstGroup = item.proposal.digits.first,
                    secondGroup = item.proposal.digits.second,
                    thirdGroup = item.proposal.digits.third,
                    authorizationMode = item.proposal.mode,
                    incoming = item.proposal.incoming,
                    localConfirmed = item.localConfirmed,
                )
            }
            val windows = pakeWindows.values
                .filter { it.expiresUnixSeconds > nowSec }
                .map { w ->
                    PakeVerificationWindowSnapshot(
                        w.registrationId,
                        w.windowId,
                        w.allowedMode,
                        w.expiresUnixSeconds,
                        w.maxAttempts,
                    )
                }
            val temporaries = temporaryByPeer.values.map { t ->
                val active = stateSnapshot != null && isTemporaryCurrent(t, stateSnapshot)
                val deadline = t.window.deadlineUs
                val remaining = when {
                    active && deadline != null -> maxOf(0L, deadline - nowUs)
                    deadline != null -> 0L
                    else -> null
                }
                TemporaryPeerAuthorizationSnapshot(
                    peerId = t.verifiedPeer,
                    logicalSessionId = t.logicalSessionId,
                    isActive = active,
                    reconnectWindowStarted = deadline != null,
                    deadlineMonotonicUs = deadline,
                    remainingMicroseconds = remaining,
                )
            }
            PairingAdmissionSnapshot(
                selectedMode = selectedModeField,
                pendingSasPrompts = prompts,
                activePakeWindows = windows,
                temporaryAuthorizations = temporaries,
                sessionAuthorizations = sessions.toList(),
            )
        }
    }

    private fun isTemporaryCurrent(entry: TemporaryEntry, current: NextCoreStateSnapshot): Boolean =
        entry.window.isActive &&
            entry.verifiedPeer.value != current.localPeer &&
            current.peers.none { it.id == entry.verifiedPeer.value && it.policy == RememberedPeerPolicy.Revoked }

    private fun isTemporaryCurrentSafe(entry: TemporaryEntry): Boolean =
        try { isTemporaryCurrent(entry, state.getSnapshot()) }
        catch (_: IllegalStateException) { false }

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
