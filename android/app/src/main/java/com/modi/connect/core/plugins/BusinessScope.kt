package com.modi.connect.core.plugins

import com.modi.connect.core.connectivity.PeerId

/** Instance scope and single-end/multi-end deployment are independent dimensions. */
sealed class BusinessScope private constructor() {
    data object Local : BusinessScope()
    class PeerScope internal constructor(val peerId: PeerId) : BusinessScope() {
        override fun equals(other: Any?): Boolean = other is PeerScope && peerId == other.peerId
        override fun hashCode(): Int = peerId.hashCode()
        override fun toString(): String = "PeerScope($peerId)"
    }

    companion object {
        fun forPeer(peerId: PeerId): PeerScope = PeerScope(peerId)
    }
}
