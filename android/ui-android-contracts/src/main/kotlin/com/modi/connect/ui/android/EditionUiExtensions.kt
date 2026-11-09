package com.modi.connect.ui.android

import com.modi.connect.update.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

/** Optional edition profile. A generic replacement host need not construct or possess an updater. */
fun IAndroidUiPlatform.editionUpdatesOrUnavailable(): IEditionUpdateCapability =
    (this as? IEditionAndroidUiPlatform)?.updates ?: UnavailableEditionUpdates

object UnavailableEditionUpdates : IEditionUpdateCapability {
    private const val message = "当前宿主未提供应用内更新服务"
    override val officialUpdatesEnabled = false
    override val state = MutableStateFlow(AndroidUpdateUiState(message = message, errorCode = "UPDATE_SERVICE_UNAVAILABLE")).asStateFlow()
    override val updateChannel = MutableStateFlow(UpdateChannel.STABLE).asStateFlow()
    override fun setUpdateChannel(channel: UpdateChannel) = message
    override suspend fun check(force: Boolean) = message
    override fun download(): Unit = throw UnsupportedOperationException(message)
    override fun install() = message
    override fun skip(): Unit = throw UnsupportedOperationException(message)
    override fun openRecovery() = message
}
