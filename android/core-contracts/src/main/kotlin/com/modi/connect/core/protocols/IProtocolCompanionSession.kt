package com.modi.connect.core.protocols

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.flow.Flow
import java.util.UUID
import java.util.Collections

sealed class ProtocolCompanionEvent(open val binding: ProtocolSessionBinding)
/** Proposal only; receipt is never local consent. */
class ProtocolCompanionRequest(override val binding: ProtocolSessionBinding, val requestId: UUID, val pluginId: PluginId,
    val source: String, requirements: List<RemoteCapabilityRequirement>) : ProtocolCompanionEvent(binding) {
    val requirements: List<RemoteCapabilityRequirement> = Collections.unmodifiableList(ArrayList(requirements))
}
/** Remote half state only, not local business/channel readiness. */
data class ProtocolCompanionDecision(override val binding: ProtocolSessionBinding, val requestId: UUID,
    val phase: PluginCompanionPhase) : ProtocolCompanionEvent(binding)
/** Optional approved Session profile. Binary/adapter own decoding, framing and replay semantics. */
interface IProtocolCompanionSession : IHostControl {
    val binding: ProtocolSessionBinding
    fun receiveEvents(): Flow<ProtocolCompanionEvent>
    suspend fun sendRequest(request: ProtocolCompanionRequest)
    suspend fun sendDecision(decision: ProtocolCompanionDecision)
}
