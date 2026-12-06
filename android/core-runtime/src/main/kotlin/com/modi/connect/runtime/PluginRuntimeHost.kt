package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.ITransport
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow

enum class PluginRuntimeState { Registered, PendingRestart, Initializing, Initialized, Releasing, Released, InitializeFailed, ReleaseFailed }
data class PluginRuntimeSnapshot(val id: PluginId, val instanceId: PluginInstanceId, val protectedCore: Boolean,
    val state: PluginRuntimeState, val failure: PluginFailure? = null)
data class HostPluginDefinition(val manifest: PluginManifest, val create: () -> IPlugin,
    val releaseImplementation: (suspend () -> Unit)? = null, val releaseCode: (suspend () -> Unit)? = null,
    val attachNative: (suspend (IPlugin, IPluginContext) -> Unit)? = null)

/** Controlled, admitted composition only. Core authority comes from the host, never role claims.
 * Bootstrap success is not application/peer/protocol Ready. Production adoption is a later slice. */
class PluginRuntimeHost(trustedCore: List<HostPluginDefinition>) {
    private val gate = Any()
    private val entries = linkedMapOf<PluginId, Entry>()
    private val activationOrder = mutableListOf<Entry>()
    private val services: ScopedServiceRegistry
    private var initialization: Deferred<Unit>? = null
    private var shutdown: Deferred<Unit>? = null
    private var shuttingDown = false
    private var coreSucceeded = false
    private val observableSnapshots = MutableStateFlow<List<PluginRuntimeSnapshot>>(emptyList())
    val snapshotChanges = observableSnapshots.asStateFlow()
    val declarations: List<PluginManifest> get() = synchronized(gate) { entries.values.map { it.definition.manifest } }
    /** Native identity/lifetime check; it exports no implementation or mutation authority. */
    fun isCurrentPlugin(instance: PluginInstanceId): Boolean = synchronized(gate) {
        !shuttingDown && entries.values.any { it.snapshot.instanceId == instance && it.snapshot.state == PluginRuntimeState.Initialized &&
            it.snapshot.failure == null && it.resources?.state == ResourceScopeState.Active }
    }
    private fun publishSnapshots() = synchronized(gate) { observableSnapshots.value = entries.values.sortedBy { it.definition.manifest.id.value }.map { it.snapshot } }

    init {
        require(trustedCore.size <= 128) { "Core composition budget exceeded" }
        trustedCore.forEach {
            validate(it)
            require(!entries.containsKey(it.manifest.id)) { "Duplicate core identity" }
            entries[it.manifest.id] = Entry(it, true, ::publishSnapshots)
        }
        val reserved = mutableMapOf<CapabilityId, PluginId>()
        trustedCore.forEach { definition -> definition.manifest.providedServices.filterNotNull().forEach { service ->
            require(reserved.put(service.capabilityId, definition.manifest.id) == null) { "Ambiguous protected service" }
        } }
        services = ScopedServiceRegistry(reserved)
        publishSnapshots()
    }

    val coreBootstrapSucceeded: Boolean get() = synchronized(gate) {
        coreSucceeded && !shuttingDown && entries.values.filter { it.snapshot.protectedCore }
            .all { it.snapshot.state == PluginRuntimeState.Initialized }
    }
    val snapshots: List<PluginRuntimeSnapshot> get() = synchronized(gate) {
        entries.values.sortedBy { it.definition.manifest.id.value }.map { it.snapshot }
    }

    /** Native read-only actual/unambiguous publications, never manifest claims or package version inference. */
    fun getPublishedCapabilities(): List<ProvidedService> = synchronized(gate) {
        services.getPublished(entries.values.filter { isCurrentPlugin(it.snapshot.instanceId) }.map { it.snapshot.instanceId }.toSet())
    }

    fun registerExternal(definition: HostPluginDefinition, activateAtStartup: Boolean = false) {
        validate(definition)
        synchronized(gate) {
            check(!shuttingDown && entries.size < 128 && !entries.containsKey(definition.manifest.id)) {
                "Duplicate/protected identity or host no longer accepts registration"
            }
            check(!activateAtStartup || initialization == null) { "Startup selection already frozen" }
            val reserved = entries.values.filter { it.snapshot.protectedCore }
                .flatMap { it.definition.manifest.providedServices.filterNotNull().map { it.capabilityId } }.toSet()
            if (definition.manifest.providedServices.filterNotNull().any { it.capabilityId in reserved })
                throw ServiceAccessException(PluginFailureCode.Unauthorized)
            val entry = Entry(definition, false, ::publishSnapshots)
            entry.activateAtStartup = activateAtStartup
            if (initialization != null && PluginRole.Transport in definition.manifest.roles)
                entry.snapshot = entry.snapshot.copy(state = PluginRuntimeState.PendingRestart)
            entries[definition.manifest.id] = entry
            publishSnapshots()
        }
    }

    suspend fun initialize() {
        val operation = synchronized(gate) {
            check(!shuttingDown) { "Host is shutting down" }
            initialization ?: run {
                val core = entries.values.filter { it.snapshot.protectedCore }
                val startup = entries.values.filter { !it.snapshot.protectedCore && (it.activateAtStartup || PluginRole.Transport in it.definition.manifest.roles) }
                operation {
                    val order = PluginDependencyGraph.order(core.map { it.definition.manifest })
                    val selected = core.map { it.definition.manifest }
                    if (selected.any { PluginVersionCompatibility.check(it, selected, PluginApiMetadata.version).isNotEmpty() })
                        throw ServiceAccessException(PluginFailureCode.Incompatible)
                    for (id in order) activateEntry(core.single { it.definition.manifest.id == id }).awaitStarted()
                    synchronized(gate) { coreSucceeded = true }
                    val externalOrder = try { PluginDependencyGraph.order((core + startup).map { it.definition.manifest }) }
                    catch (error: PluginGraphException) {
                        synchronized(gate) { startup.forEach { it.snapshot = it.snapshot.copy(state = PluginRuntimeState.InitializeFailed,
                            failure = PluginFailure(PluginFailureCode.DependencyMissing, error.issue.name)) } }
                        return@operation
                    }
                    for (id in externalOrder) {
                        val entry = startup.singleOrNull { it.definition.manifest.id == id } ?: continue
                        try { activateEntry(entry).awaitStarted() }
                        catch (_: Exception) { /* Failure is retained on the optional entry, not healthy core. */ }
                    }
                }.also { initialization = it }
            }
        }
        operation.awaitStarted()
    }

    suspend fun activateExternal(id: PluginId) {
        val operation = synchronized(gate) {
            check(coreSucceeded && !shuttingDown) { "Core bootstrap unavailable" }
            val entry = checkNotNull(entries[id])
            check(!entry.snapshot.protectedCore && PluginRole.Transport !in entry.definition.manifest.roles) { "Core/transport changes require restart" }
            activateEntry(entry)
        }
        operation.awaitStarted()
    }

    /** Host package-manager control; never replace a live, protected, transport or unconfirmed implementation. */
    fun replaceReleasedExternal(definition: HostPluginDefinition) = synchronized(gate) {
        validate(definition)
        val old = entries[definition.manifest.id]
        if (old == null) { registerExternal(definition); return@synchronized }
        check(!shuttingDown && !old.snapshot.protectedCore && old.snapshot.state == PluginRuntimeState.Released &&
            PluginRole.Transport !in old.definition.manifest.roles && PluginRole.Transport !in definition.manifest.roles)
        entries.remove(definition.manifest.id)
        try { registerExternal(definition) } catch (error: Exception) { entries[definition.manifest.id] = old; throw error }
        activationOrder.removeAll { it === old }
        Unit
    }
    fun removeReleasedExternal(id: PluginId) = synchronized(gate) {
        val entry = entries[id] ?: return@synchronized
        check(!entry.snapshot.protectedCore && PluginRole.Transport !in entry.definition.manifest.roles && entry.snapshot.state == PluginRuntimeState.Released)
        entries.remove(id); activationOrder.removeAll { it === entry }
        publishSnapshots()
        Unit
    }

    fun createBusiness(id: PluginId, scope: BusinessScope): BusinessInstanceController = synchronized(gate) {
        check(coreSucceeded && !shuttingDown) { "Core bootstrap unavailable" }
        val entry = checkNotNull(entries[id])
        check(entry.snapshot.state == PluginRuntimeState.Initialized)
        val plugin = entry.implementation as? IBusinessPlugin ?: error("No initialized business implementation")
        entry.businesses.removeAll { it.snapshot.state == BusinessInstanceState.Released }
        check(entry.businesses.size < 128) { "Business owner budget exceeded" }
        val factory = entry.businessFactory ?: SerializedBusinessFactory(plugin).also { entry.businessFactory = it }
        val loadInstance = entry.snapshot.instanceId
        BusinessInstanceController(factory, BusinessInstanceId.new(), scope) { request, resources ->
            synchronized(gate) {
                check(!shuttingDown && entry.snapshot.state == PluginRuntimeState.Initialized && entry.snapshot.instanceId == loadInstance) {
                    "Business belongs to an inactive plugin load"
                }
                services.bindConsumer(entry.definition.manifest, loadInstance,
                    resources as? OwnedResourceScope ?: error("Host-owned scope required"), request)
            }
        }.also { entry.businesses.add(it) }
    }

    suspend fun deactivateExternal(id: PluginId) {
        val operation = synchronized(gate) {
            val entry = checkNotNull(entries[id])
            check(!entry.snapshot.protectedCore && PluginRole.Transport !in entry.definition.manifest.roles) { "Protected/transport implementation cannot be hot removed" }
            check(entries.values.none { candidate -> candidate !== entry && candidate.snapshot.state == PluginRuntimeState.Initialized &&
                (candidate.definition.manifest.packageDependencies.filterNotNull().any { it.pluginId == id } ||
                    candidate.definition.manifest.serviceDependencies.filterNotNull().any { dependency ->
                        entry.definition.manifest.providedServices.filterNotNull().any { it.capabilityId == dependency.capabilityId }
                    }) }) { "Active dependents still use this provider" }
            check(!services.hasHealthyConsumers(entry.snapshot.instanceId)) { "Healthy consumers still use this provider" }
            releaseEntry(entry)
        }
        operation.awaitStarted()
    }

    /** Cancelling a caller's wait does not abandon this retained cleanup. */
    suspend fun shutdown() {
        val operation = synchronized(gate) {
            shuttingDown = true
            shutdown ?: operation {
                val all = synchronized(gate) { entries.values.toList() }
                val errors = mutableListOf<Throwable>()
                for (entry in all) entry.initialization?.cancel()
                // Join actual completion even when initialization ignores cancellation.
                initialization?.let { it.start(); it.join() }
                val order = synchronized(gate) { (activationOrder.asReversed() + all.asReversed()).distinct() }
                for (entry in order) try { releaseEntry(entry).awaitStarted() } catch (error: Exception) { errors.add(error) }
                if (errors.isNotEmpty()) throw OwnedCleanupException(errors)
            }.also { shutdown = it }
        }
        operation.awaitStarted()
    }

    private fun activateEntry(entry: Entry): Deferred<Unit> = synchronized(gate) {
        if (entry.snapshot.state == PluginRuntimeState.Initialized || entry.snapshot.state == PluginRuntimeState.Initializing)
            return@synchronized checkNotNull(entry.initialization)
        check(!shuttingDown && entry.snapshot.state in listOf(PluginRuntimeState.Registered, PluginRuntimeState.Released)) {
            "Prior lifecycle has not released successfully"
        }
        for (dependency in entry.definition.manifest.packageDependencies.filterNotNull().filter { !it.optional })
            if (entries[dependency.pluginId]?.snapshot?.state != PluginRuntimeState.Initialized)
                throw ServiceAccessException(PluginFailureCode.DependencyMissing)
        val available = entries.values.filter { it.snapshot.state == PluginRuntimeState.Initialized }.map { it.definition.manifest }
        if (PluginVersionCompatibility.check(entry.definition.manifest, available, PluginApiMetadata.version).isNotEmpty())
            throw ServiceAccessException(PluginFailureCode.Incompatible)
        val resources = OwnedResourceScope()
        entry.resources = resources
        entry.implementation = null; entry.businessFactory = null; entry.businesses.clear(); entry.constructionAttempted = false
        entry.implementationRelease = null; entry.release = null
        entry.snapshot = entry.snapshot.copy(instanceId = PluginInstanceId.new(), state = PluginRuntimeState.Initializing, failure = null)
        val instanceId = entry.snapshot.instanceId
        resources.workFaulted = { error -> ownedWorkFailed(entry, resources, instanceId, error) }
        operation {
            try {
                currentCoroutineContext().ensureActive()
                synchronized(gate) { entry.constructionAttempted = true }
                val plugin = entry.definition.create()
                synchronized(gate) { entry.implementation = plugin }
                check(PluginRole.Transport !in entry.definition.manifest.roles || plugin is ITransport) { "Transport role lacks ITransport" }
                val context = PluginContext(entry.definition.manifest.id, instanceId,
                    services.bindConsumer(entry.definition.manifest, instanceId, resources), resources)
                plugin.initialize(context)
                currentCoroutineContext().ensureActive()
                if (plugin is IServicePlugin) plugin.registerServices(services.bindPublisher(entry.definition.manifest, instanceId, resources))
                check(entry.definition.manifest.providedServices.filterNotNull().all { services.hasPublished(instanceId, it.capabilityId) }) {
                    "Declared service export was not published"
                }
                entry.definition.attachNative?.invoke(plugin, context)
                currentCoroutineContext().ensureActive()
                synchronized(gate) {
                    if (shuttingDown || entry.snapshot.state != PluginRuntimeState.Initializing) throw CancellationException("Initialization invalidated")
                    entry.snapshot = entry.snapshot.copy(state = PluginRuntimeState.Initialized)
                    activationOrder.add(entry)
                }
            } catch (error: Exception) {
                withContext(NonCancellable) {
                    val failures = cleanup(entry)
                    synchronized(gate) { entry.snapshot = entry.snapshot.copy(
                        state = if (failures.isEmpty()) PluginRuntimeState.InitializeFailed else PluginRuntimeState.ReleaseFailed,
                        failure = PluginFailure(if (failures.isEmpty()) PluginFailureCode.InternalFailure else PluginFailureCode.CleanupIncomplete, error.javaClass.simpleName)) }
                    if (failures.isNotEmpty()) throw OwnedCleanupException(listOf(error) + failures)
                }
                throw error
            }
        }.also { entry.initialization = it }
    }

    private fun releaseEntry(entry: Entry): Deferred<Unit> = synchronized(gate) {
        entry.release ?: operation {
            if (entry.resources == null) {
                synchronized(gate) { entry.snapshot = entry.snapshot.copy(state = PluginRuntimeState.Released) }
                return@operation
            }
            entry.initialization?.cancel()
            entry.resources?.requestStop()
            entry.initialization?.join()
            val errors = cleanup(entry).toMutableList()
            if (errors.isEmpty()) try { entry.definition.releaseCode?.invoke() } catch (error: Exception) { errors.add(error) }
            synchronized(gate) { entry.snapshot = entry.snapshot.copy(
                state = if (errors.isEmpty()) PluginRuntimeState.Released else PluginRuntimeState.ReleaseFailed,
                failure = if (errors.isEmpty()) entry.snapshot.failure else PluginFailure(PluginFailureCode.CleanupIncomplete, "Owned plugin cleanup failed")) }
            if (errors.isNotEmpty()) throw OwnedCleanupException(errors)
        }.also { entry.release = it; entry.snapshot = entry.snapshot.copy(state = PluginRuntimeState.Releasing) }
    }

    private suspend fun cleanup(entry: Entry): List<Throwable> {
        val errors = mutableListOf<Throwable>()
        val resources = checkNotNull(entry.resources)
        resources.requestStop()
        val businesses = synchronized(gate) { entry.businesses.toList() }
        for (business in businesses) try { business.stop() } catch (error: Exception) { errors.add(error) }
        if (errors.isNotEmpty()) return errors // No implementation/code release with unconfirmed business cleanup.
        val release = synchronized(gate) {
            entry.implementationRelease ?: operation {
                entry.implementation?.let { plugin -> entry.definition.releaseImplementation?.invoke() ?: plugin.release() }
            }.also { entry.implementationRelease = it }
        }
        try { release.awaitStarted() } catch (error: Exception) { errors.add(error) }
        try { resources.stop() } catch (error: Exception) { errors.add(error) }
        if (entry.constructionAttempted && entry.implementation == null)
            errors.add(IllegalStateException("Constructor failed before an owned implementation could be tracked; cleanup is unconfirmed"))
        return errors
    }

    private fun ownedWorkFailed(entry: Entry, resources: OwnedResourceScope, instance: PluginInstanceId, error: Throwable) {
        val operation = synchronized(gate) {
            if (entry.resources !== resources || entry.snapshot.instanceId != instance ||
                entry.snapshot.state !in listOf(PluginRuntimeState.Initializing, PluginRuntimeState.Initialized)) return
            entry.snapshot = entry.snapshot.copy(failure = PluginFailure(PluginFailureCode.InternalFailure, error.javaClass.simpleName))
            if (entry.snapshot.protectedCore) coreSucceeded = false
            services.revokeProvider(instance)
            releaseEntry(entry)
        }
        // Deferred retains the failure; shutdown/deactivation observes it. No fire-and-forget throwing launch.
        operation.start()
    }

    private fun validate(definition: HostPluginDefinition) {
        require(PluginManifestValidator.checkShape(definition.manifest).isEmpty()) { "Invalid static plugin declaration" }
        require(definition.manifest.roles.none { it == PluginRole.DataPipeline || it == PluginRole.Policy || it == PluginRole.ExternalBridge }) {
            "Reserved plugin role is not enabled in this runtime"
        }
    }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { body() }
            .also { it.invokeOnCompletion { root.complete() } }
    }
    private suspend fun Deferred<Unit>.awaitStarted() { start(); await() }
    private class Entry(val definition: HostPluginDefinition, protectedCore: Boolean, val changed: () -> Unit) {
        var snapshot = PluginRuntimeSnapshot(definition.manifest.id, PluginInstanceId.new(), protectedCore, PluginRuntimeState.Registered)
            set(value) { field = value; changed() }
        var activateAtStartup = false
        var resources: OwnedResourceScope? = null
        var implementation: IPlugin? = null
        var constructionAttempted = false
        var businessFactory: IBusinessPlugin? = null
        var initialization: Deferred<Unit>? = null
        var implementationRelease: Deferred<Unit>? = null
        var release: Deferred<Unit>? = null
        val businesses = mutableListOf<BusinessInstanceController>()
    }
    private data class PluginContext(override val pluginId: PluginId, override val instanceId: PluginInstanceId,
        override val services: IServiceResolver, override val resources: IResourceScope) : IPluginContext
    private class SerializedBusinessFactory(val implementation: IBusinessPlugin) : IBusinessPlugin {
        private val gate = Any()
        override fun createInstance(context: IBusinessContext): IBusinessInstance = synchronized(gate) { implementation.createInstance(context) }
    }
}
