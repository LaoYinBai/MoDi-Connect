package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.lang.reflect.InvocationTargetException
import java.lang.reflect.Modifier
import java.lang.reflect.Proxy
import java.util.concurrent.Future
import java.util.concurrent.CompletionStage
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.Continuation
import kotlinx.coroutines.*
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.Flow

/** Scoped synchronous/suspend calls and cold Flow collection; unmanaged Job contracts remain unadmitted.
 * Factories register resources through IServiceBindingContext. Cooperative guards are NOT a sandbox. */
class ScopedServiceRegistry(
    reserved: Map<CapabilityId, PluginId> = emptyMap(),
    private val compatible: (String, String) -> Boolean = PluginVersionRange::matches,
) {
    private val reserved = reserved.toMap()
    private val gate = Any()
    private val entries = mutableListOf<Entry>()

    fun bindPublisher(manifest: PluginManifest, instance: PluginInstanceId, resources: OwnedResourceScope): IServicePublisher {
        validateOwner(manifest, instance)
        return object : IServicePublisher {
            override fun <T : Any> publish(capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T) =
                publishService(manifest, instance, resources, capability, contract, factory)
            override fun <T : Any> publishAsyncFactory(capability: CapabilityId, contract: Class<T>, factory: suspend (IServiceBindingContext) -> T) =
                publishFactory(manifest, instance, resources, capability, contract, factory)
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

    internal fun getPublished(owners: Set<PluginInstanceId>): List<ProvidedService> = synchronized(gate) {
        entries.filter { it.provider in owners && it.active && it.scope.state == ResourceScopeState.Active }
            .groupBy { it.capability }.filterValues { it.size == 1 }.map { (capability, group) -> ProvidedService(capability, group.single().version) }.sortedBy { it.capabilityId.value }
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
                method.parameterTypes.dropLast(1).any { Continuation::class.java.isAssignableFrom(it) } ||
                    listOf(Job::class.java, Future::class.java, CompletionStage::class.java)
                        .any { it.isAssignableFrom(method.returnType) }
            }) throw ServiceAccessException(PluginFailureCode.Incompatible)
        ServiceContractShape.validate(contract)
        if (hierarchy.any { it.name.startsWith("com.modi.connect.core.transports.") ||
                it == IServicePublisher::class.java || it == IServiceResolver::class.java || it == IResourceScope::class.java || it == IServiceConsumerContext::class.java })
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
    }

    private fun <T : Any> publishService(manifest: PluginManifest, instance: PluginInstanceId, scope: OwnedResourceScope,
        capability: CapabilityId, contract: Class<T>, factory: (IServiceConsumerContext) -> T): IServiceRegistration =
        publishFactory(manifest, instance, scope, capability, contract) { factory(it) }
    private fun <T : Any> publishFactory(manifest: PluginManifest, instance: PluginInstanceId, scope: OwnedResourceScope,
        capability: CapabilityId, contract: Class<T>, factory: suspend (IServiceBindingContext) -> T): IServiceRegistration {
        validateContract(contract)
        val declaration = manifest.providedServices.singleOrNull { it?.capabilityId == capability }
            ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
        if (reserved[capability]?.let { it != manifest.id } == true) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val entry = Entry(instance, capability, declaration.contractVersion, contract, factory, scope)
        val registration = object : IServiceRegistration {
            override suspend fun release() = releaseService(entry)
        }
        entry.cleanup = scope.trackCleanup({ registration.release() })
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
        val lease = Lease<T>(entry, scope) { binding -> synchronized(gate) { entry.bindings.remove(binding); Unit } }
        synchronized(gate) { entry.bindings.add(lease) }
        try {
            lease.attachOwners()
            lease.checkActive()
            val call = lease.enterCall()
            try {
                val binding = BindingContext(context.pluginId, context.instanceId, context.business, lease.resources)
                val target = kotlinx.coroutines.coroutineScope {
                    val handle = lease.resources.stoppingSignal.invokeOnCompletion { cancel(CancellationException("Service binding stopping")) }
                    try { kotlinx.coroutines.currentCoroutineContext().ensureActive(); entry.factory(binding) } finally { handle.dispose() }
                }
                lease.bind(contract, contract.cast(target))
            } finally { call.close() }
            kotlinx.coroutines.currentCoroutineContext().ensureActive()
            lease.checkActive()
            return lease
        } catch (error: Throwable) {
            try { withContext(NonCancellable) { lease.release() } } catch (cleanup: Throwable) { error.addSuppressed(cleanup) }
            throw error
        }
    }

    private suspend fun releaseService(entry: Entry) {
        val task = synchronized(gate) {
            entry.release ?: run {
                check(!entry.active || entry.scope.state != ResourceScopeState.Active || entry.consumers.get() == 0) { "Healthy consumers still use this provider" }
                entry.released = true; entry.active = false
                val bindings = entry.bindings.toList()
                retainedCleanup {
                    val outcomes = supervisorScope { bindings.map { async { runCatching { it.releaseBinding() } } }.awaitAll() }
                    val errors = outcomes.mapNotNull { it.exceptionOrNull() }
                    if (errors.isNotEmpty()) throw OwnedCleanupException(errors)
                    synchronized(gate) { entries.remove(entry) }; entry.cleanup?.close()
                }.also { entry.release = it }
            }
        }
        task.start(); task.await()
    }

    private class Entry(val provider: PluginInstanceId, val capability: CapabilityId, val version: String,
        val contract: Class<*>, val factory: suspend (IServiceBindingContext) -> Any, val scope: OwnedResourceScope) {
        @Volatile var active = false
        @Volatile var released = false
        val consumers = AtomicInteger()
        var release: Deferred<Unit>? = null
        var cleanup: AutoCloseable? = null
        val bindings = mutableSetOf<Binding>()
    }
    private data class ConsumerContext(override val pluginId: PluginId, override val instanceId: PluginInstanceId,
        override val business: BusinessInstanceRequest?) : IServiceConsumerContext
    private data class BindingContext(override val pluginId: PluginId, override val instanceId: PluginInstanceId,
        override val business: BusinessInstanceRequest?, override val resources: IResourceScope) : IServiceBindingContext
    private interface Binding { suspend fun releaseBinding() }

    private class Lease<T : Any>(val entry: Entry, val consumer: OwnedResourceScope, val removed: (Binding) -> Unit) : IServiceLease<T>, Binding {
        private val gate = Any()
        private val released = AtomicBoolean()
        private var calls = 0
        private val drained = CompletableDeferred<Unit>()
        private var releaseTask: Deferred<Unit>? = null
        private var consumerCleanup: AutoCloseable? = null
        private var providerCleanup: AutoCloseable? = null
        private val cleanupFailure = AtomicReference<Throwable?>()
        val resources = OwnedResourceScope().also { it.workFaulted = consumer::reportChildWorkFailure }
        private var facade: T? = null
        fun checkActive() {
            if (released.get() || !entry.active || consumer.state != ResourceScopeState.Active || entry.scope.state != ResourceScopeState.Active || resources.state != ResourceScopeState.Active || cleanupFailure.get() != null)
                throw ServiceAccessException(PluginFailureCode.Unavailable)
        }
        fun attachOwners() = synchronized(gate) {
            checkActive()
            consumerCleanup = consumer.trackCleanup({ release() }, resources)
            providerCleanup = entry.scope.trackCleanup({ release() }, resources)
        }
        fun enterCall(): AutoCloseable = synchronized(gate) {
            checkActive(); calls++
            val returned = AtomicBoolean()
            AutoCloseable { if (returned.compareAndSet(false, true)) synchronized(gate) { if (--calls == 0 && released.get()) drained.complete(Unit); Unit } }
        }
        fun bind(contract: Class<T>, target: T) {
            facade = contract.cast(Proxy.newProxyInstance(contract.classLoader, arrayOf(contract)) { proxy, method, args ->
                if (method.returnType == Flow::class.java) {
                    checkActive()
                    return@newProxyInstance ScopedFlowCall.create(target, method, args ?: emptyArray(), ::enterCall,
                        ::checkActive, resources.stoppingSignal) { cleanupFailure.compareAndSet(null, it) }
                }
                if (method.parameterTypes.lastOrNull() == Continuation::class.java)
                    return@newProxyInstance ScopedSuspendCall.invoke(target, method, args ?: emptyArray(), ::enterCall, ::checkActive, resources.stoppingSignal)
                val call = enterCall()
                try { if (method.declaringClass == Any::class.java) when (method.name) {
                    "equals" -> proxy === args?.firstOrNull()
                    "hashCode" -> System.identityHashCode(proxy)
                    "toString" -> "ScopedService(${entry.capability.value})"
                    else -> error("Unknown object method")
                } else try { method.invoke(target, *(args ?: emptyArray())) }
                catch (error: InvocationTargetException) { throw error.targetException }
                } finally { call.close() }
            })
        }
        override val service: T get() { checkActive(); return checkNotNull(facade) }
        override suspend fun release() = releaseBinding()
        override suspend fun releaseBinding() {
            val task = synchronized(gate) {
                released.set(true); if (calls == 0) drained.complete(Unit)
                releaseTask ?: retainedCleanup {
                    resources.requestStop()
                    drained.await()
                    val failures = mutableListOf<Throwable>()
                    runCatching { resources.stop() }.exceptionOrNull()?.let(failures::add)
                    cleanupFailure.get()?.let(failures::add)
                    if (failures.isNotEmpty()) throw OwnedCleanupException(failures)
                    consumerCleanup?.close(); providerCleanup?.close()
                    entry.consumers.decrementAndGet(); removed(this@Lease)
                }.also { releaseTask = it }
            }
            task.start(); task.await()
        }
    }
}

// Retained single-flight cleanup. Cancelling a waiter never abandons the owner operation.
private fun retainedCleanup(action: suspend () -> Unit): Deferred<Unit> {
    val root = SupervisorJob()
    return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
        try { action() } finally { root.complete() }
    }
}
