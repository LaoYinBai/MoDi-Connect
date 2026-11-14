package com.modi.connect.peers

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.peers.*
import java.util.Collections

/** Host-only persistence port, never exported through the ordinary SDK or service resolver. */
interface IPeerMemoryStore {
    fun getPeers(): List<KnownPeerSnapshot>
    fun remember(id: PeerId, alias: String?)
    fun revoke(id: PeerId)
}
internal class InMemoryPeerMemoryStore : IPeerMemoryStore {
    private val peers = linkedMapOf<PeerId, String?>()
    private val trust = mutableMapOf<PeerId, PeerTrustState>()
    override fun getPeers(): List<KnownPeerSnapshot> = Collections.unmodifiableList(peers.entries.sortedBy { it.key.value }.map { KnownPeerSnapshot(it.key, it.value, trust.getValue(it.key)) })
    override fun remember(id: PeerId, alias: String?) {
        if (trust[id] == PeerTrustState.Revoked) return
        check(peers.size < 256 || id in peers) { "Peer budget exceeded" }; peers[id] = alias; trust[id] = PeerTrustState.Remembered
    }
    override fun revoke(id: PeerId) { if (id in peers) trust[id] = PeerTrustState.Revoked }
}
