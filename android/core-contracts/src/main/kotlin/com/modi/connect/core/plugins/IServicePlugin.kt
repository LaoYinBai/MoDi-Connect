package com.modi.connect.core.plugins

interface IServicePlugin { fun registerServices(publisher: IServicePublisher) }
interface IServicePublisher {
    fun <T : Any> publish(capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T): IServiceRegistration
    /** Register lazy suspend creation; acquisition waits within its own cancellable binding.
     * Register owned effects on context.resources before suspending for I/O. */
    fun <T : Any> publishAsyncFactory(capability: CapabilityId, contract: Class<T>, factory: suspend (IServiceBindingContext) -> T): IServiceRegistration
}
interface IServiceRegistration { suspend fun release() }
interface IServiceConsumerContext {
    val pluginId: PluginId
    val instanceId: PluginInstanceId
    val business: BusinessInstanceRequest?
}
/** Optional factory context; this scope belongs to one service lease, never the whole provider/consumer. */
interface IServiceBindingContext : IServiceConsumerContext { val resources: IResourceScope }
// Unchecked on JVM so guarded interface calls retain the typed failure (not UndeclaredThrowableException).
class ServiceAccessException(val code: PluginFailureCode) : RuntimeException("Service access rejected: $code")
