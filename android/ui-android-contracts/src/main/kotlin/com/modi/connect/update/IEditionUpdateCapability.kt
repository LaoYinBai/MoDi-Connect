package com.modi.connect.update

import kotlinx.coroutines.flow.StateFlow

enum class AndroidUpdateStage { IDLE, CHECKING, AVAILABLE, DOWNLOADING, READY, INSTALLING, FAILED }

data class AndroidUpdateUiState(
    val stage: AndroidUpdateStage = AndroidUpdateStage.IDLE,
    val available: PlatformUpdate? = null,
    val progress: Float = 0f,
    val message: String = "",
    val errorCode: String? = null,
    val canRecover: Boolean = false,
)

interface IEditionUpdateCapability : com.modi.connect.core.plugins.IHostControl {
    val officialUpdatesEnabled: Boolean
    val state: StateFlow<AndroidUpdateUiState>
    val updateChannel: StateFlow<UpdateChannel>
    fun setUpdateChannel(channel: UpdateChannel): String
    suspend fun check(force: Boolean = false): String
    fun download()
    fun install(): String
    fun skip()
    fun openRecovery(): String
}
