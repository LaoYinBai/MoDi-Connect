package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.lang.reflect.InvocationTargetException
import java.lang.reflect.Modifier
import java.lang.reflect.Proxy
import java.util.concurrent.Future
import java.util.concurrent.CompletionStage
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.coroutines.Continuation
import kotlinx.coroutines.Job
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow

/** Scoped synchronous control calls only. Async/stream bindings belong to P05.
 * Factories are side-effect-free. Cooperative ownership guards are NOT a malicious-code sandbox. */
class ScopedServiceRegistry(
    reserved: Map<CapabilityId, PluginId> = emptyMap(),
    private val compatible: (String, String) -> Boolean = { requested, provided -> requested == "*" || requested == provided },
) {
    private val reserved = reserved.toMap()
    private val gate = Any()
    private val entries = mutableListOf<Entry>()

    fun bindPublisher(manifest: PluginManifest, instance: PluginInstanceId, resources: OwnedResourceScope): IServicePublisher {
        validateOwner(manifest, instance)
        return object : IServicePublisher {
            override fun <T : Any> publish(capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T) =
                publishService(manifest, instance, resources, capability, contract, factory)
        }
    }

    fun bindConsumer(manifest: PluginManifest, instance: PluginInstanceId, resources: OwnedResourceScope,
        business: BusinessInstanceRequest? = null): IServiceResolver {
        validateOwner(manifest, instance)
        val context = ConsumerContext(manifest.id, instance, business)
        return object : IServiceResolver {
            override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> =
                acquireService(manifest, context, resources, capability, contract)
        }
    }

    /** Eligibility only; revocation is not physical cleanup or successful Stop. */
    fun revokeProvider(instance: PluginInstanceId) = synchronized(gate) {
        entries.filter { it.provider == instance }.forEach { it.active = false }
    }

    internal fun hasPublished(instance: PluginInstanceId, capability: CapabilityId): Boolean = synchronized(gate) {
        entries.any { it.provider == instance && it.capability == capability && it.active }
    }

    internal fun hasHealthyConsumers(instance: PluginInstanceId): Boolean = synchronized(gate) {
        entries.any { it.provider == instance && it.active && it.consumers.get() > 0 }
    }

    private fun validateOwner(manifest: PluginManifest, instance: PluginInstanceId) {
        if (instance.value == java.util.UUID(0, 0) || PluginManifestValidator.checkShape(manifest).isNotEmpty())
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
    }

    private fun validateContract(contract: Class<*>) {
        val hierarchy = mutableSetOf<Class<*>>()
        fun visit(type: Class<*>) { if (hierarchy.add(type)) type.interfaces.forEach(::visit) }
        visit(contract)
        if (!contract.isInterface || hierarchy.any { !Modifier.isPublic(it.modifiers) } ||
            AutoCloseable::class.java.isAssignableFrom(contract) || contract.methods.any { method ->
                method.parameterTypes.any { Continuation::class.java.isAssignableFrom(it) } ||
                    listOf(Job::class.java, Flow::class.java, Future::class.java, CompletionStage::class.java)
                        .any { it.isAssignableFrom(method.returnType) }
            }) throw ServiceAccessException(PluginFailureCode.Incompatible)
        if (hierarchy.any { it.name.startsWith("com.modi.connect.core.transports.") ||
                it == IServicePublisher::class.java || it == IServiceResolver::class.java || it == IResourceScope::class.java })
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
    }

    private fun <T : Any> publishService(manifest: PluginManifest, instance: PluginInstanceId, scope: OwnedResourceScope,
        capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T): IServiceRegistration {
        validateContract(contract)
        val declaration = manifest.providedServices.singleOrNull { it?.capabilityId == capability }
            ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
        if (reserved[capability]?.let { it != manifest.id } == true) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val entry = Entry(instance, capability, declaration.contractVersion, contract, factory, scope)
        val registration = object : IServiceRegistration {
            override suspend fun release() = releaseService(entry)
        }
        scope.defer { registration.release() }
        synchronized(gate) {
            if (scope.state != ResourceScopeState.Active || entry.released) throw ServiceAccessException(PluginFailureCode.Unavailable)
            check(entries.size < 256 && entries.none { it.provider == instance && it.capability == capability }) {
                "Duplicate service or registry budget exceeded"
            }
            entry.active = true
            entries.add(entry)
        }
        return registration
    }

    private suspend fun <T : Any> acquireService(manifest: PluginManifest, context: ConsumerContext,
        scope: OwnedResourceScope, capability: CapabilityId, contract: Class<T>): IServiceLease<T> {
        kotlinx.coroutines.currentCoroutineContext().ensureActive()
        validateContract(contract)
        val dependency = manifest.serviceDependencies.singleOrNull { it?.capabilityId == capability }
            ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val entry = synchronized(gate) {
            if (scope.state != ResourceScopeState.Active) throw ServiceAccessException(PluginFailureCode.Unavailable)
            val candidates = entries.filter { it.capability == capability && it.active && it.scope.state == ResourceScopeState.Active }
            if (candidates.isEmpty()) throw ServiceAccessException(PluginFailureCode.DependencyMissing)
            if (candidates.size != 1) throw ServiceAccessException(PluginFailureCode.Incompatible)
            candidates.single().also {
                if (it.contract != contract || !compatible(dependency.contractRange, it.version))
                    throw ServiceAccessException(PluginFailureCode.Incompatible)
                it.consumers.incrementAndGet()
            }
        }
        val lease = Lease<T>(entry, scope)
        try {
            scope.defer { lease.release() }
            lease.checkActive()
            val target = contract.cast(entry.factory(context))
            lease.bind(contract, target)
            kotlinx.coroutines.currentCoroutineContext().ensureActive()
            lease.checkActive()
            return lease
        } catch (error: Throwable) { lease.release(); throw error }
    }

    private fun releaseService(entry: Entry) = synchronized(gate) {
        if (entry.released) return@synchronized
        check(!entry.active || entry.consumers.get() == 0) { "Healthy consumers still use this provider" }
        entry.released = true; entry.active = false
        entries.remove(entry)
        Unit
    }

    private class Entry(val provider: PluginInstanceId, val capability: CapabilityId, val version: String,
        val contract: Class<*>, val factory: (IServiceConsumerContext) -> Any, val scope: OwnedResourceScope) {
        @Volatile var active = false
        @Volatile var released = false
        val consumers = AtomicInteger()
    }
    private data class ConsumerContext(override val pluginId: PluginId, override val instanceId: PluginInstanceId,
        override val business: BusinessInstanceRequest?) : IServiceConsumerContext

    private class Lease<T : Any>(val entry: Entry, val consumer: OwnedResourceScope) : IServiceLease<T> {
        private val released = AtomicBoolean()
        private var facade: T? = null
        fun checkActive() {
            if (released.get() || !entry.active || consumer.state != ResourceScopeState.Active || entry.scope.state != ResourceScopeState.Active)
                throw ServiceAccessException(PluginFailureCode.Unavailable)
        }
        fun bind(contract: Class<T>, target: T) {
            facade = contract.cast(Proxy.newProxyInstance(contract.classLoader, arrayOf(contract)) { proxy, method, args ->
                checkActive()
                if (method.declaringClass == Any::class.java) when (method.name) {
                    "equals" -> proxy === args?.firstOrNull()
                    "hashCode" -> System.identityHashCode(proxy)
                    "toString" -> "ScopedService(${entry.capability.value})"
                    else -> error("Unknown object method")
                } else try { method.invoke(target, *(args ?: emptyArray())) }
                catch (error: InvocationTargetException) { throw error.targetException }
            })
        }
        override val service: T get() { checkActive(); return checkNotNull(facade) }
        override suspend fun release() { if (released.compareAndSet(false, true)) entry.consumers.decrementAndGet() }
    }
}
