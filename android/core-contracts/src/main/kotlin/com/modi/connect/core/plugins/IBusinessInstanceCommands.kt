package com.modi.connect.core.plugins

import com.modi.connect.core.connectivity.SessionId

/** Selected trusted UI control only. The host creates ownership IDs; cancelling a wait does not
 * abandon accepted work. Stop finally retires this request and joins cleanup, never a shared Session. */
interface IBusinessInstanceCommands : IHostControl {
    fun getSnapshots(): List<BusinessInstanceSnapshot>
    suspend fun prepare(plugin: PluginId, session: SessionId?): BusinessInstanceRequest
    suspend fun start(request: BusinessInstanceRequest): BusinessInstanceSnapshot
    suspend fun stop(request: BusinessInstanceRequest): BusinessInstanceSnapshot
}
