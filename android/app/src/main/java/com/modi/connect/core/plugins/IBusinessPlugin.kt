package com.modi.connect.core.plugins

enum class BusinessInstanceState { Created, Starting, Running, Stopping, Stopped, StartFailed, StopFailed, Released }
enum class PluginFailureCode { Unavailable, Incompatible, Unauthorized, Cancelled, DependencyMissing, CleanupIncomplete, InternalFailure }
data class PluginFailure(val code: PluginFailureCode, val diagnostic: String)
data class BusinessInstanceRequest(val id: BusinessInstanceId, val scope: BusinessScope, val generation: ExecutionGeneration)
data class BusinessInstanceSnapshot(val id: BusinessInstanceId, val scope: BusinessScope,
    val generation: ExecutionGeneration, val state: BusinessInstanceState, val failure: PluginFailure? = null)

interface IBusinessPlugin {
    fun createInstance(request: BusinessInstanceRequest): IBusinessInstance
}

/** Per-instance serialized Stop→completed cleanup→Start; failed/cancelled Stop forbids replacement. */
interface IBusinessInstance {
    val snapshot: BusinessInstanceSnapshot
    suspend fun start()
    suspend fun stop()
}
