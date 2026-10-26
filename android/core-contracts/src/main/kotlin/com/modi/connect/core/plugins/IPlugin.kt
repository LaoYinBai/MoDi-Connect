package com.modi.connect.core.plugins

/** Host serializes initialization/release. Cancellation does not prove cleanup completed. */
interface IPlugin {
    suspend fun initialize(context: IPluginContext)
    suspend fun release()
}

interface IPluginContext {
    val pluginId: PluginId
    val instanceId: PluginInstanceId
    val services: IServiceResolver
    val resources: IResourceScope
}

/** Host-bound resolution, not mutable registry or unscoped platform access. */
interface IServiceResolver {
    suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T>
}

/** Release only this consumer's usage, never a shared provider. */
interface IServiceLease<out T : Any> {
    val service: T
    suspend fun release()
}
