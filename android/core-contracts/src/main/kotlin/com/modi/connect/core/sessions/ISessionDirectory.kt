package com.modi.connect.core.sessions

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*

// Ownership topology only. TransportBound never means successful I/O, authenticated, wire Ready or Streaming.
enum class PeerSessionPhase { Created, TransportBound, Closing, Closed, Failed }
data class SessionConnectionSnapshot(val id: ConnectionId, val provider: TransportProviderId, val bindingGeneration: ExecutionGeneration)
data class SessionBusinessSnapshot(val ownerId: PluginInstanceId, val id: BusinessInstanceId, val generation: ExecutionGeneration, val channel: ChannelId)
data class PeerSessionSnapshot(val id: SessionId, val localPeer: PeerId, val remotePeer: PeerId, val ownerId: PluginInstanceId,
    val phase: PeerSessionPhase, val connections: List<SessionConnectionSnapshot>, val businesses: List<SessionBusinessSnapshot>, val failure: PluginFailure? = null)
data class SessionDirectorySnapshot(val sessions: List<PeerSessionSnapshot>)
interface ISessionDirectory { fun getSnapshot(): SessionDirectorySnapshot }
enum class SessionSubscriptionState { None, Active, Stopped, Failed }
data class SessionSubscriptionSnapshot(val state: SessionSubscriptionState, val failure: PluginFailure? = null)
fun interface ISessionSnapshotObserver { fun onSnapshot(snapshot: SessionDirectorySnapshot) }
interface ISessionUpdates {
    fun subscribe(observer: ISessionSnapshotObserver)
    fun getStatus(): SessionSubscriptionSnapshot
}

enum class ConnectionUsePhase { Active, Releasing, Released, Revoked, ReleaseFailed }
enum class ConnectionOwnerPhase { Active, Closing, Closed, CloseFailed }
data class ConnectionUseSnapshot(val connectionId: ConnectionId, val sessionId: SessionId, val ownerId: PluginInstanceId,
    val businessId: BusinessInstanceId, val generation: ExecutionGeneration, val purpose: CapabilityId, val phase: ConnectionUsePhase,
    val connectionPhase: ConnectionOwnerPhase, val failure: PluginFailure? = null, val cleanupFailure: PluginFailure? = null)
/** Only this usage can be released. No physical connection or shared close authority is exposed. */
interface IConnectionUsageLease {
    fun getSnapshot(): ConnectionUseSnapshot
    suspend fun release(): ConnectionUseSnapshot
}
