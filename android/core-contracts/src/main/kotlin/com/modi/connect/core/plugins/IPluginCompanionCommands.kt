package com.modi.connect.core.plugins

import com.modi.connect.core.protocols.ProtocolSessionBinding
import java.util.UUID

enum class PluginCompanionPhase {
    AwaitingConsent, Reviewing, AwaitingConfirmation, Installing, AwaitingCapability, Ready, Declined, Cancelled, Revoked, Expired, Failed
}
/** Ready means the requested LOCAL capability is actually published on a current authenticated binding.
 * It does not grant a business Channel or prove that both peers are ready. */
data class PluginCompanionSnapshot(val requestId: UUID, val binding: ProtocolSessionBinding, val pluginId: PluginId,
    val source: String, val phase: PluginCompanionPhase, val review: PluginImportReview? = null, val failureCode: String? = null)
/** Selected trusted UI control only. Remote request, fetch consent and exact package confirmation are distinct. */
interface IPluginCompanionCommands : IHostControl {
    suspend fun getSnapshots(): List<PluginCompanionSnapshot>
    suspend fun respond(requestId: UUID, accepted: Boolean): PluginCompanionSnapshot
    suspend fun confirmInstall(requestId: UUID, accepted: Boolean): PluginCompanionSnapshot
    suspend fun cancel(requestId: UUID): PluginCompanionSnapshot
}
