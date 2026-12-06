package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.ProvidedService
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.core.protocols.ProtocolSessionPhase
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import java.util.UUID

/** Session state derives from this owner, the local commit receipt and a schedulable native Path. */
internal class ProtocolHostSessionState(instance: ByteArray) {
    private data class Recovery(val mode: Int, val cycle: ByteArray, val submittedAt: Long, val complete: (Long, Long) -> Unit)
    private val owner = instance.copyOf()
    private var authorization: ByteArray? = null
    private var peerKeyPin: ByteArray? = null
    private var peerKeyAlgorithm = 0
    private var peer: PeerId? = null
    private var mode: ProtocolAuthorizationMode? = null
    private var revision = 0L
    private var grantDeadline = 0L
    private var nativePhase = 0
    private var recovering = false
    private var withdrawn = false
    private var withdrawal: ProtocolHostReceipt? = null
    private var confirmAdmission: (() -> Unit)? = null
    private var confirmationFailed = false
    private var expectedRecovery: Recovery? = null
    private var lastRecoveryGeneration = 0L
    private var temporaryActive: (() -> Boolean)? = null
    private var temporaryDeadline: (() -> Long?)? = null
    private var nativeTemporaryDeadline: Long? = null
    private var longTermActive: (() -> Boolean)? = null
    private var lastEvent = 0L
    private var peerCapabilityRevision = 0L
    private var peerCatalog = emptyList<ProvidedService>()
    private val paths = mutableMapOf<Int, ByteArray>()
    private val knownPathNonces = mutableMapOf<Int, ByteArray>()
    private val states = MutableStateFlow(ProtocolSessionPhase.Authenticating)
    val phases: StateFlow<ProtocolSessionPhase> = states.asStateFlow()

    init { require(owner.size == 16) }

    val phase: ProtocolSessionPhase
        @Synchronized get() = when {
            nativePhase == 10 -> ProtocolSessionPhase.Closed
            nativePhase == 9 || nativePhase == 11 -> ProtocolSessionPhase.Failed
            !policyAllowsUse() -> ProtocolSessionPhase.Revoked
            nativePhase == 8 -> ProtocolSessionPhase.Closing
            confirmationFailed -> ProtocolSessionPhase.Failed
            recovering && authorization != null -> ProtocolSessionPhase.Recovering
            nativePhase == 6 && authorization != null && paths.isNotEmpty() && confirmAdmission == null -> ProtocolSessionPhase.Authenticated
            else -> ProtocolSessionPhase.Authenticating
        }

    @Synchronized
    fun acceptHostCommit(request: ProtocolHostAdmission.Request, confirm: (() -> Unit)? = null) {
        check(!withdrawn && nativePhase in 3..5 && authorization == null)
        require(request.owner.owns(owner)) { "Commit belongs to another native instance" }
        val grant = requireNotNull(request.prepared)
        peer = request.remotePeer.toProtocolPeerId()
        peerKeyPin = request.publicKey
        peerKeyAlgorithm = request.identityAlgorithm
        authorization = grant.authorization.copyOf()
        mode = if (request.mode == 1) ProtocolAuthorizationMode.LongTerm else ProtocolAuthorizationMode.Temporary
        revision = grant.revision
        grantDeadline = grant.deadlineUs
        confirmAdmission = confirm
        states.value = phase
    }

    @Synchronized
    fun verifiedPeer(): PeerId? = peer.takeIf { phase == ProtocolSessionPhase.Authenticated }

    @Synchronized
    fun peerCapabilities(): List<ProvidedService> =
        if (phase == ProtocolSessionPhase.Authenticated) peerCatalog.toList() else emptyList()

    @Synchronized
    fun authorizationMode(): ProtocolAuthorizationMode? = mode.takeIf { phase == ProtocolSessionPhase.Authenticated }

    @Synchronized
    fun temporaryDeadlineMonotonicUs(): Long? =
        if (phase == ProtocolSessionPhase.Authenticated && mode == ProtocolAuthorizationMode.Temporary) temporaryDeadline?.invoke()
        else null

    data class ActivePathScope(val alias: Int, val usageId: ByteArray, val generation: Long)

    @Synchronized
    fun tryGetPathBindingNonce(alias: Int): ByteArray? =
        paths[alias]?.copyOfRange(0, 16) ?: knownPathNonces[alias]?.copyOf()

    @Synchronized
    fun getActivePathScopes(): List<ActivePathScope> {
        if (phase != ProtocolSessionPhase.Authenticated || paths.isEmpty()) return emptyList()
        return paths.entries.sortedBy { it.key }.map { (alias, scope) ->
            ActivePathScope(
                alias = alias,
                usageId = scope.copyOfRange(16, 32),
                generation = ByteBuffer.wrap(scope, 32, 8).order(ByteOrder.LITTLE_ENDIAN).long,
            )
        }
    }

    @Synchronized
    fun trackAcceptedRecovery(mode: Int, cycle: ByteArray, submittedAt: Long, complete: (Long, Long) -> Unit) {
        require(mode in 1..2 && cycle.size == 16 && cycle.any { it != 0.toByte() }) { "Invalid recovery operation" }
        check(nativePhase == 7 && phase == ProtocolSessionPhase.Recovering && expectedRecovery == null) {
            "Session cannot track this recovery operation"
        }
        expectedRecovery = Recovery(mode, cycle.copyOf(), submittedAt, complete)
    }

    // Only the identity already verified by this Session can authenticate retained recovery.
    @Synchronized
    fun prepareFreshRecovery(io: ProtocolHostIo, cycle: ByteArray, submittedAt: Long,
        budgets: List<Pair<UUID, Long>>, complete: (Long, Long) -> Unit): ProtocolHostReceipt {
        require(io.owns(owner) && cycle.size == 16 && cycle.any { it != 0.toByte() } && budgets.size <= 256
        ) { "Invalid retained Session recovery association" }
        check(nativePhase == 7 && phase == ProtocolSessionPhase.Recovering && expectedRecovery == null) {
            "Session cannot start retained recovery"
        }
        val peerKey = peerKeyPin
        check(peerKeyAlgorithm == 1 && peerKey != null && peerKey.size == 32 && peerKey.any { it != 0.toByte() }) {
            "No admitted initial identity pin for retained recovery"
        }
        val operation = cycle.copyOf()
        val random = SecureRandom()
        val body = ByteBuffer.allocate(123 + 24 * budgets.size).order(ByteOrder.LITTLE_ENDIAN)
        val deadline = nativeTemporaryDeadline ?: grantDeadline
        body.put(2).put(operation).put(checkNotNull(authorization)).putLong(revision)
            .put(ByteArray(16).also(random::nextBytes)).put(ByteArray(16).also(random::nextBytes))
            .putLong(1).put(peerKey).putLong(if (deadline == -1L) 0 else deadline).putShort(budgets.size.toShort())
        val seen = mutableSetOf<Pair<UUID, Long>>()
        for ((id, generation) in budgets) {
            require(id != UUID(0, 0) && generation != 0L && seen.add(id to generation)) { "Invalid retained Channel budget" }
            body.order(ByteOrder.BIG_ENDIAN).putLong(id.mostSignificantBits).putLong(id.leastSignificantBits)
            body.order(ByteOrder.LITTLE_ENDIAN).putLong(generation)
        }
        return ProtocolHostReceipt(io.command(14, body.array())) { trackAcceptedRecovery(2, operation, submittedAt, complete) }
    }

    @Synchronized
    fun bindTemporaryLifetime(isActive: () -> Boolean, deadline: () -> Long?) {
        check(authorization != null && mode == ProtocolAuthorizationMode.Temporary && !withdrawn &&
            nativePhase < 8 && temporaryActive == null
        ) { "Session cannot replace its temporary authority" }
        temporaryActive = isActive
        temporaryDeadline = deadline
    }

    @Synchronized
    fun bindLongTermAuthority(isActive: () -> Boolean) {
        check(authorization != null && mode == ProtocolAuthorizationMode.LongTerm && !withdrawn &&
            nativePhase == 6 && longTermActive == null
        ) { "Session cannot replace its long-term authority" }
        longTermActive = isActive
    }

    private fun policyAllowsUse() = !withdrawn && temporaryActive?.invoke() != false && longTermActive?.invoke() != false

    @Synchronized
    fun maintainAuthority(io: ProtocolHostIo, now: Long): ProtocolHostReceipt? {
        require(io.owns(owner)) { "Foreign native I/O owner" }
        if (longTermActive?.invoke() == false) return prepareWithdrawal(io)
        val active = temporaryActive ?: return null
        val id = authorization ?: return null
        if (nativePhase >= 8) return null
        if (!active()) return if (nativeTemporaryDeadline?.let { now >= it } == true) null else prepareWithdrawal(io)
        if (withdrawn) return null
        val deadline = temporaryDeadline?.invoke() ?: return null
        if (nativeTemporaryDeadline == deadline) return null
        check(nativeTemporaryDeadline?.let { deadline <= it } != false) { "Temporary authority deadline cannot move later" }
        val body = ByteBuffer.allocate(32).order(ByteOrder.LITTLE_ENDIAN).put(id).putLong(revision).putLong(deadline).array()
        return ProtocolHostReceipt(io.command(22, body)) {
            synchronized(this) { nativeTemporaryDeadline = deadline }
        }
    }

    /** Local authority is revoked before native cleanup; keep the exact command for backpressure. */
    @Synchronized
    fun prepareWithdrawal(io: ProtocolHostIo): ProtocolHostReceipt? {
        require(io.owns(owner)) { "Foreign native I/O owner" }
        withdrawal?.let { return it }
        val id = authorization ?: return null
        if (withdrawn || nativePhase >= 8) return null
        val body = ByteBuffer.allocate(26).order(ByteOrder.LITTLE_ENDIAN).put(id).putLong(revision).array()
        val pending = ProtocolHostReceipt(io.command(21, body)) {
            synchronized(this) { withdrawal = null }
        }
        withdrawal = pending
        withdraw(id, revision)
        return pending
    }

    @Synchronized
    fun withdraw(id: ByteArray, revision: Long): Boolean {
        if (withdrawn || authorization?.contentEquals(id) != true || this.revision != revision) return false
        withdrawn = true
        paths.clear()
        confirmAdmission = null
        expectedRecovery = null
        states.value = phase
        return true
    }

    @Synchronized
    fun observe(output: ByteArray, now: Long? = null) {
        if (output.size < 35) throw IOException("Truncated native state")
        val bytes = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        val sequence = bytes.getLong(4)
        if (bytes.getShort(0).toInt() != 1 || !output.copyOfRange(12, 28).contentEquals(owner) ||
            bytes.getInt(28) != output.size - 32 || java.lang.Long.compareUnsigned(sequence, lastEvent) <= 0
        ) throw IOException("Native state belongs to another owner or is stale")
        when (bytes.getShort(2).toInt()) {
            7 -> {
                val value = output[32].toInt()
                if (output.size != 35 || value !in 0..11 || nativePhase == 10 ||
                    nativePhase in listOf(8, 9, 11) && value in 0..7
                ) throw IOException("Invalid native Session phase")
                if (value == 7 && nativePhase != 7) {
                    paths.clear()
                    knownPathNonces.clear()
                    recovering = true
                }
                nativePhase = value
                if (value >= 8) {
                    paths.clear()
                    knownPathNonces.clear()
                }
            }
            10 -> {
                if (output.size != 44) throw IOException("Invalid native failure")
                if (output[32] == 0.toByte() && bytes.getLong(33) == 0L &&
                    bytes.getShort(41).toInt() in setOf(9, 13, 16) && nativePhase != 10
                ) {
                    nativePhase = 11
                    paths.clear()
                    knownPathNonces.clear()
                }
            }
            16 -> {
                if (output.size != 77) throw IOException("Invalid native Path state")
                val alias = bytes.getInt(32)
                val generation = bytes.getLong(68)
                val state = output[76].toInt()
                val scope = output.copyOfRange(36, 76) // Binding nonce, usage ID, generation.
                if (alias == 0 || generation == 0L || state !in 1..5 ||
                    (0 until 16).all { scope[it] == 0.toByte() } ||
                    (16 until 32).all { scope[it] == 0.toByte() }
                ) throw IOException("Invalid native Path scope")
                if (state in 1..4 && !withdrawn && nativePhase < 8 && knownPathNonces.size < 256) {
                    knownPathNonces[alias] = scope.copyOfRange(0, 16)
                } else if (state == 5) {
                    knownPathNonces.remove(alias)
                }
                val current = paths[alias]
                if (state == 4 && !withdrawn && nativePhase < 8) {
                    if (current == null) {
                        if (paths.size >= 256) throw IOException("Path capacity exceeded")
                        paths[alias] = scope
                    } else if (!scope.contentEquals(current)) {
                        throw IOException("Native Path alias is already bound")
                    }
                } else if (state == 5 && current != null && scope.contentEquals(current)) {
                    paths.remove(alias)
                }
            }
            17 -> {
                if (output.size != 65 || now == null) throw IOException("Invalid native recovery event")
                if (nativePhase < 8 && policyAllowsUse()) completeRecovery(bytes, now)
            }
            18 -> observePeerCapabilities(bytes)
            else -> throw IOException("Unexpected native state event")
        }
        lastEvent = sequence
        if (nativePhase >= 8) {
            confirmAdmission = null
            expectedRecovery = null
        }
        if (nativePhase == 6 && paths.isNotEmpty() && expectedRecovery == null) {
            recovering = false
            confirmAdmission?.let {
                try { it() }
                catch (error: Exception) {
                    confirmationFailed = true
                    paths.clear()
                    states.value = ProtocolSessionPhase.Failed
                    throw error
                } finally { confirmAdmission = null }
            }
        }
        states.value = phase
    }

    private fun observePeerCapabilities(bytes: ByteBuffer) {
        bytes.position(32)
        if (bytes.remaining() < 12) throw IOException("Truncated native peer capability snapshot")
        val revision = bytes.long
        val length = bytes.short.toInt() and 0xffff
        val count = bytes.short.toInt() and 0xffff
        if (java.lang.Long.compareUnsigned(revision, peerCapabilityRevision) <= 0 ||
            length != bytes.remaining() + 2 || count > 64 || authorization == null || nativePhase !in 6..7
        ) throw IOException("Invalid native peer capability snapshot")

        val capabilities = ArrayList<ProvidedService>(count)
        repeat(count) {
            val service = readCapabilityField(bytes)
            val version = readCapabilityField(bytes)
            if (bytes.remaining() < 6 || bytes.get().toInt() !in 1..3 ||
                bytes.get().toInt() !in 1..7 || bytes.int == 0
            ) throw IOException("Invalid native peer capability flags")
            if (service != ProtocolHostCapabilities.AUDIO_SERVICE)
                CapabilityId.tryParse(service)?.let { capabilities.add(ProvidedService(it, version)) }
        }
        if (bytes.hasRemaining()) throw IOException("Trailing native peer capability data")
        peerCapabilityRevision = revision
        peerCatalog = capabilities
    }

    private fun readCapabilityField(bytes: ByteBuffer): String {
        if (bytes.remaining() < 2) throw IOException("Truncated native peer capability field")
        val size = bytes.short.toInt() and 0xffff
        if (size !in 1..128 || size > bytes.remaining()) throw IOException("Invalid native peer capability field length")
        val value = ByteArray(size).also { bytes.get(it) }.decodeToString(throwOnInvalidSequence = true)
        if (value.any(Char::isISOControl)) throw IOException("Invalid native peer capability text")
        return value
    }

    private fun completeRecovery(bytes: ByteBuffer, now: Long) {
        val expected = expectedRecovery
        val generation = bytes.getLong(49)
        val completedAt = bytes.getLong(57)
        if (!recovering || expected == null || bytes.get(32).toInt() != expected.mode ||
            !bytes.array().copyOfRange(33, 49).contentEquals(expected.cycle) ||
            java.lang.Long.compareUnsigned(generation, lastRecoveryGeneration) <= 0 ||
            java.lang.Long.compareUnsigned(completedAt, expected.submittedAt) < 0 ||
            java.lang.Long.compareUnsigned(completedAt, now) > 0
        ) throw IOException("Native recovery does not match the current operation")
        lastRecoveryGeneration = generation
        expectedRecovery = null
        try { expected.complete(generation, completedAt) }
        catch (error: Exception) {
            confirmationFailed = true
            paths.clear()
            states.value = ProtocolSessionPhase.Failed
            throw error
        }
    }
}

internal fun ByteArray.toProtocolPeerId(): PeerId {
    require(size == 32)
    val digits = "0123456789abcdef"
    return PeerId.parse(buildString(64) {
        for (byte in this@toProtocolPeerId) {
            val value = byte.toInt() and 255
            append(digits[value ushr 4])
            append(digits[value and 15])
        }
    })
}
