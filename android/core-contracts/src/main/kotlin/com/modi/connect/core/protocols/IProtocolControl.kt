package com.modi.connect.core.protocols

import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.flow.Flow
import java.util.Collections

/** Correlation only, not proof of identity or authorization. */
data class ProtocolSessionBinding(val localPeer: PeerId, val expectedPeer: PeerId, val sessionId: SessionId,
    val connectionId: ConnectionId, val connectionGeneration: ExecutionGeneration)
enum class ProtocolSessionPhase { Authenticating, Authenticated, Closing, Closed, Revoked, Failed, Recovering }
class ProtocolSessionSnapshot(val binding: ProtocolSessionBinding, val phase: ProtocolSessionPhase,
    peerCapabilities: List<ProvidedService>, val failure: PluginFailure? = null) {
    val peerCapabilities: List<ProvidedService> = Collections.unmodifiableList(ArrayList(peerCapabilities))
}
class ProtocolAvailability(val artifactVersion: String, val sourceCommit: String, val vectorSha256: String,
    supportedFeatures: List<ProvidedService>, val failure: PluginFailure? = null) {
    val supportedFeatures: List<ProvidedService> = Collections.unmodifiableList(ArrayList(supportedFeatures))
}
interface IProtocolStatus { fun getSnapshot(): ProtocolAvailability }

enum class ProtocolAuthorizationMode { LongTerm, Temporary }

/** Host-only view of the current admission on this exact Session binding. */
interface IProtocolAuthorizationStatus : IHostControl {
    fun getCurrentAuthorizationMode(binding: ProtocolSessionBinding): ProtocolAuthorizationMode?
}

/** Own byte usage only; release cannot close a physical connection still used by others. */
interface IProtocolConnectionUsage : IHostControl {
    val ownerId: PluginInstanceId
    val binding: ProtocolSessionBinding
    val descriptor: TransportProviderDescriptor
    val isActive: Boolean
    suspend fun send(bytes: ByteArray): TransportSendReceipt
    fun receive(): Flow<ByteArray>
    suspend fun release()
}
/** Failure retains usage with caller. Successful return transfers that usage to this one session.
 * IDs, discovery and TransportBound never authenticate the target; only approved binary evidence can. */
interface IProtocolControl : IHostControl {
    fun getSnapshot(): ProtocolAvailability
    fun isCurrentAuthenticated(binding: ProtocolSessionBinding): Boolean
    suspend fun openSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease
}
interface IProtocolSessionLease : IHostControl {
    fun getSnapshot(): ProtocolSessionSnapshot
    /** Current binding's validated state/capability changes, ending on close. Subscription cancellation is not Session close. */
    fun watch(): Flow<ProtocolSessionSnapshot>
    suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease
    suspend fun close()
}
class ProtocolCapabilityUnavailableException(val code: String) : IllegalStateException("Protocol capability unavailable: $code")
