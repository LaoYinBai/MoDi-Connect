package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.peers.*
import com.modi.connect.peers.IPeerMemoryStore
import java.util.Collections

/** One authoritative persistent policy, no independently mutable in-memory trust cache. */
class StatePeerMemoryStore(private val state: NextCoreStateStore) : IPeerMemoryStore {
    override fun getPeers(): List<KnownPeerSnapshot> = Collections.unmodifiableList(state.getSnapshot().peers.sortedBy { it.id }.map {
        KnownPeerSnapshot(PeerId.parse(it.id), it.alias, if (it.policy == RememberedPeerPolicy.Revoked) PeerTrustState.Revoked else PeerTrustState.Remembered)
    })
    override fun remember(id: PeerId, alias: String?) = state.remember(id, alias)
    override fun revoke(id: PeerId) = state.revoke(id)
}
