package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import java.io.File

/** Protected by product composition, not a role claim. Services are bound to the resolver's exact consumer identity. */
class PluginDataPlugin(private val ownedDirectory: (PluginId) -> File) : IPlugin, IServicePlugin {
    private val stores = mutableMapOf<PluginId, IPluginDataStore>()
    override suspend fun initialize(context: IPluginContext) = Unit
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(capability, IPluginDataStore::class.java) { context ->
            synchronized(stores) { stores.getOrPut(context.pluginId) { FilePluginDataStore(ownedDirectory(context.pluginId)) } }
        }
    }
    override suspend fun release() = Unit
    companion object {
        val capability get() = CapabilityId.parse("plugin.data")
        val declaration get() = PluginManifest(PluginId.parse("core.plugin-data"), "modi.core", "0.1.0", "^0.1.7",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")))
    }
}
