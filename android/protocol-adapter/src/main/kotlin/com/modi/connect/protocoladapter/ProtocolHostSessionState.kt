package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.core.protocols.ProtocolSessionPhase
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Session state derives from this owner, the local commit receipt and a schedulable native Path. */
internal class ProtocolHostSessionState(instance: ByteArray) {
    private val owner = instance.copyOf()
    private var authorization: ByteArray? = null
    private var peer: PeerId? = null
    private var mode: ProtocolAuthorizationMode? = null
    private var revision = 0L
    private var nativePhase = 0
    private var recovering = false
    private var withdrawn = false
    private var withdrawal: ProtocolHostReceipt? = null
    private var confirmAdmission: (() -> Unit)? = null
    private var confirmationFailed = false
    private var lastEvent = 0L
    private val paths = mutableMapOf<Int, ByteArray>()
    private val states = MutableStateFlow(ProtocolSessionPhase.Authenticating)
    val phases: StateFlow<ProtocolSessionPhase> = states.asStateFlow()

    init { require(owner.size == 16) }

    val phase: ProtocolSessionPhase
        @Synchronized get() = when {
            nativePhase == 10 -> ProtocolSessionPhase.Closed
            withdrawn -> ProtocolSessionPhase.Revoked
            nativePhase == 8 -> ProtocolSessionPhase.Closing
            confirmationFailed || nativePhase == 9 || nativePhase == 11 -> ProtocolSessionPhase.Failed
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
        authorization = grant.authorization.copyOf()
        mode = if (request.mode == 1) ProtocolAuthorizationMode.LongTerm else ProtocolAuthorizationMode.Temporary
        revision = grant.revision
        confirmAdmission = confirm
        states.value = phase
    }

    @Synchronized
    fun verifiedPeer(): PeerId? = peer.takeIf { phase == ProtocolSessionPhase.Authenticated }

    @Synchronized
    fun authorizationMode(): ProtocolAuthorizationMode? = mode.takeIf { phase == ProtocolSessionPhase.Authenticated }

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
        states.value = phase
        return true
    }

    @Synchronized
    fun observe(output: ByteArray) {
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
                    recovering = true
                }
                nativePhase = value
                if (value >= 8) paths.clear()
            }
            10 -> {
                if (output.size != 44) throw IOException("Invalid native failure")
                if (output[32] == 0.toByte() && bytes.getLong(33) == 0L &&
                    bytes.getShort(41).toInt() in setOf(9, 13, 16) && nativePhase != 10
                ) {
                    nativePhase = 11
                    paths.clear()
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
            else -> throw IOException("Unexpected native state event")
        }
        lastEvent = sequence
        if (nativePhase >= 8) confirmAdmission = null
        if (nativePhase == 6 && paths.isNotEmpty()) {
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
