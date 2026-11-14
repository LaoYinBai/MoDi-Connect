package com.modi.connect.protocoladapter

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
    private var revision = 0L
    private var nativePhase = 0
    private var withdrawn = false
    private var lastEvent = 0L
    private val paths = mutableMapOf<Int, Long>()
    private val states = MutableStateFlow(ProtocolSessionPhase.Authenticating)
    val phases: StateFlow<ProtocolSessionPhase> = states.asStateFlow()

    init { require(owner.size == 16) }

    val phase: ProtocolSessionPhase
        @Synchronized get() = when {
            nativePhase == 10 -> ProtocolSessionPhase.Closed
            withdrawn -> ProtocolSessionPhase.Revoked
            nativePhase == 8 -> ProtocolSessionPhase.Closing
            nativePhase == 9 || nativePhase == 11 -> ProtocolSessionPhase.Failed
            nativePhase == 7 && authorization != null -> ProtocolSessionPhase.Recovering
            nativePhase == 6 && authorization != null && paths.isNotEmpty() -> ProtocolSessionPhase.Authenticated
            else -> ProtocolSessionPhase.Authenticating
        }

    @Synchronized
    fun acceptHostCommit(id: ByteArray, revision: Long) {
        check(!withdrawn && nativePhase in 3..5 && authorization == null)
        require(id.size == 16 && id.any { it != 0.toByte() } && revision != 0L)
        authorization = id.copyOf()
        this.revision = revision
        states.value = phase
    }

    @Synchronized
    fun withdraw(id: ByteArray, revision: Long): Boolean {
        if (withdrawn || authorization?.contentEquals(id) != true || this.revision != revision) return false
        withdrawn = true
        paths.clear()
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
                if (alias == 0 || generation == 0L || state !in 1..5)
                    throw IOException("Invalid native Path scope")
                if (state == 4 && !withdrawn && nativePhase < 8) {
                    if (paths.size >= 256 && alias !in paths) throw IOException("Path capacity exceeded")
                    paths[alias] = generation
                } else if (state == 5 && paths[alias] == generation) {
                    paths.remove(alias)
                }
            }
            else -> throw IOException("Unexpected native state event")
        }
        lastEvent = sequence
        states.value = phase
    }
}
