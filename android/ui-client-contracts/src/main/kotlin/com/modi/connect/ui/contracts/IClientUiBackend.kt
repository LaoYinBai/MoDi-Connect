package com.modi.connect.ui.contracts

import com.modi.connect.ui.model.*
import com.modi.connect.ui.link.MoDiQrCode
import com.modi.connect.ui.runtime.LinkStartRequest
import kotlinx.coroutines.flow.StateFlow

/** Current single-active client presentation profile. Borrowed commands/state only: no host lifecycle,
 * native capture authorization, concrete link manager or protocol implementation is granted to a UI. */
interface IClientUiBackend {
    val connections: com.modi.connect.core.peers.IPeerConnectionCommands? get() = null
    val pairingAdmission: com.modi.connect.core.peers.IPairingAdmissionCommands? get() = null
    val businessInstances: com.modi.connect.core.plugins.IBusinessInstanceCommands? get() = null
    val pluginImports: com.modi.connect.core.plugins.IPluginImportCommands? get() = null
    val pluginCommands: com.modi.connect.core.plugins.IPluginManagementCommands? get() = null
    val trustDirectory: com.modi.connect.core.trust.ITrustDomainDirectory? get() = null
    val trustRecovery: com.modi.connect.core.trust.ITrustRecoveryCommands? get() = null
    /** Prepare an exact authenticated target before requesting native capture consent. */
    suspend fun prepareStart(request: LinkStartRequest): Boolean = true
    /** Pass an opaque scanned presentation to the approved protocol; UI never parses wire identity. */
    suspend fun applyInvitation(presentation: String) { reportError("当前后端不支持连接邀请") }
    val audioStates: StateFlow<AudioUiState>
    val pluginCatalog: IPluginCatalogView get() = UnavailablePluginCatalogView
    val hasMediaProjection: Boolean
    val batteryOptimizationIgnored: Boolean
    val muteRecoveryPending: Boolean
    fun currentStartRequest(): LinkStartRequest
    suspend fun selectLink(choice: LinkChoice): LinkStartRequest?
    suspend fun selectLanDevice(device: LanDeviceUiModel): LinkStartRequest?
    suspend fun applyP2pPair(qr: MoDiQrCode)
    fun setPermissionRequesting(requesting: Boolean)
    fun reportError(message: String)
    fun cancelPermissionRequest(message: String)
    fun selectPipeline(route: Int)
    fun requestStart(request: LinkStartRequest)
    fun stopStreaming()
    fun setStreamVolume(value: Float): Float
    fun adjustStreamVolumeUp(): Boolean
    fun adjustStreamVolumeDown(): Boolean
    fun clearPairing(): String
    fun dismissKeepAliveGuide()
    fun resetConfiguration(): String
    fun forceDisconnect(): String
    fun networkDiagnostics(): String
    fun diagnosticsText(): String
    fun audioConfigLabel(): String
}
