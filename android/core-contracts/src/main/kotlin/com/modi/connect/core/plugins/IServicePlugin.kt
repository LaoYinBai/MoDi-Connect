package com.modi.connect.core.plugins

interface IServicePlugin { fun registerServices(publisher: IServicePublisher) }
interface IServicePublisher {
    fun <T : Any> publish(capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T): IServiceRegistration
}
interface IServiceRegistration { suspend fun release() }
interface IServiceConsumerContext {
    val pluginId: PluginId
    val instanceId: PluginInstanceId
    val business: BusinessInstanceRequest?
}
// Unchecked on JVM so guarded interface calls retain the typed failure (not UndeclaredThrowableException).
class ServiceAccessException(val code: PluginFailureCode) : RuntimeException("Service access rejected: $code")
