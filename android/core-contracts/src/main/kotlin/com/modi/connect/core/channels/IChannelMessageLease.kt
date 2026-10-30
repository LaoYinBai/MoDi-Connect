package com.modi.connect.core.channels

import kotlinx.coroutines.flow.Flow

/** Approved adapter's per-channel/direction sequence, not an authentication or Session grant. */
class ChannelSequence private constructor(val value: ULong, val bitWidth: Int) {
    companion object {
        fun from(value: ULong, bitWidth: Int): ChannelSequence {
            require(bitWidth in 1..64 && (bitWidth == 64 || value <= (ULong.MAX_VALUE shr (64 - bitWidth)))) {
                "Sequence does not fit its declared space"
            }
            return ChannelSequence(value, bitWidth)
        }
    }
    override fun equals(other: Any?): Boolean = other is ChannelSequence && value == other.value && bitWidth == other.bitWidth
    override fun hashCode(): Int = 31 * value.hashCode() + bitWidth
}

/** Snapshot payload; absent metadata stays absent, never assigned from arrival order. */
class ChannelMessage(payload: ByteArray, val sequence: ChannelSequence? = null) {
    private val bytes = payload.copyOf()
    val payload: ByteArray get() = bytes.copyOf()
}

/** Optional view of the same scoped usage. One receive consumer chooses raw or messages, never both.
 * No wire definition or capability grant: unsupported/unapproved adapters must refuse this view. */
interface IChannelMessageLease : IChannelLease {
    fun receiveMessages(): Flow<ChannelMessage>
}
