package com.modi.connect.core.peers

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.ExecutionGeneration
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.plugins.PluginInstanceId
import java.time.Instant
import java.util.UUID

// Remembered is a local user decision, never cryptographic authentication or wire Ready.
enum class PeerTrustState { Remembered, Revoked }
enum class TargetAvailability { Available, Unavailable }
data class KnownPeerSnapshot(val id: PeerId, val alias: String?, val trust: PeerTrustState)
data class PeerObservationSnapshot(val id: UUID, val provider: TransportProviderId, val endpoint: TransportEndpoint,
    val advertisedName: String?, val claimedPeer: PeerId?, val generation: ExecutionGeneration, val expiresAt: Instant)
data class ConfirmedPeerTarget(val confirmationId: UUID, val ownerId: PluginInstanceId, val observationId: UUID, val provider: TransportProviderId, val endpoint: TransportEndpoint,
    val expectedPeer: PeerId?, val generation: ExecutionGeneration, val availability: TargetAvailability)
data class PeerDirectorySnapshot(val revision: Long, val peers: List<KnownPeerSnapshot>,
    val observations: List<PeerObservationSnapshot>, val targets: List<ConfirmedPeerTarget>)

/** Immutable query only. This surface cannot connect, grant trust or mutate discovery sources. */
interface IPeerDirectory { fun getSnapshot(): PeerDirectorySnapshot }
