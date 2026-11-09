package com.modi.connect.platform.runtime

import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import java.util.Collections

/** Public trusted-UI control over real host-created instances, with one child scope per request. */
internal class BusinessInstancesPlugin(private val host: () -> PluginRuntimeHost, private val sessions: SessionDirectoryPlugin,
    private val channels: BusinessChannelServicesPlugin, private val requiresNativeProfile: (PluginId) -> Boolean) : IPlugin, IBusinessInstanceCommands {
    companion object {
        val declaration = PluginManifest(PluginId.parse("core.business-instances"), "modi.core", "0.1.0", "^0.1.23", roles = listOf(PluginRole.CoreService),
            packageDependencies = listOf("core.sessions", "core.channels").map { PackageDependency(PluginId.parse(it), "*") })
    }
    private val gate = Any(); private val entries = linkedMapOf<BusinessInstanceId, Entry>()
    private val history = linkedMapOf<BusinessInstanceRequest, BusinessInstanceSnapshot>()
    private var resources: IResourceScope? = null; private var monitor: IOwnedWork? = null; private var closing = false; private var shutdown: Deferred<Unit>? = null
    override fun getSnapshots(): List<BusinessInstanceSnapshot> = synchronized(gate) { Collections.unmodifiableList(entries.values.map { it.controller.snapshot } + history.values) }
    override suspend fun initialize(context: IPluginContext) {
        resources = context.resources; context.resources.defer { release() }
        monitor = context.resources.launch {
            while (currentCoroutineContext().isActive) {
                delay(250)
                val current = synchronized(gate) { entries.values.toList() }
                for (entry in current) if (!host().isCurrentPlugin(entry.owner) || entry.controller.snapshot.state in listOf(BusinessInstanceState.Released, BusinessInstanceState.StartFailed) || entry.session != null && entry.session.getSnapshot().phase != ProtocolSessionPhase.Authenticated) {
                    try { stopEntry(entry).await() }
                    catch (cancelled: CancellationException) { currentCoroutineContext().ensureActive() }
                    catch (_: Exception) { /* Failed cleanup stays in this exact retained entry. */ }
                }
            }
        }
    }
    override suspend fun prepare(plugin: PluginId, session: SessionId?): BusinessInstanceRequest {
        currentCoroutineContext().ensureActive(); var created: Entry? = null; var child: IChildResourceScope? = null
        try {
            return synchronized(gate) {
                if (closing || resources == null || entries.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
                if (requiresNativeProfile(plugin)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                val root = host(); val declaration = root.declarations.singleOrNull { it.id == plugin }
                val identity = root.snapshots.singleOrNull { it.id == plugin && it.state == PluginRuntimeState.Initialized }
                if (identity == null || declaration == null || PluginRole.Business !in declaration.roles) throw ServiceAccessException(PluginFailureCode.Unavailable)
                val peer = session?.let(sessions::findAuthenticatedSession)
                if (peer != null && declaration.remoteRequirements.filterNotNull().any { requirement -> peer.getSnapshot().peerCapabilities.count { it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion) } != 1 })
                    throw ServiceAccessException(PluginFailureCode.DependencyMissing)
                val owned = resources!!.createChild(); child = owned
                val controller = root.createBusiness(plugin, if (peer == null) BusinessScope.Local else BusinessScope.forPeer(peer.getSnapshot().binding.expectedPeer))
                val entry = Entry(controller, owned, identity.instanceId, peer); created = entry; entries[entry.request.id] = entry
                if (peer != null) { val binding = channels.bind(identity.instanceId, entry.request, peer); owned.resources.defer { binding.close() } }
                owned.resources.defer { controller.release() }
                entry.request
            }
        } catch (preparing: Throwable) {
            withContext(NonCancellable) {
                try { val entry = created; if (entry != null) stopEntry(entry).await() else child?.release() }
                catch (cleanup: Throwable) { cleanup.addSuppressed(preparing); throw cleanup }
            }
            throw preparing
        }
    }
    override suspend fun start(request: BusinessInstanceRequest): BusinessInstanceSnapshot {
        val (entry, work) = synchronized(gate) {
            val entry = requireEntry(request)
            if (entry.stop != null || !host().isCurrentPlugin(entry.owner) || entry.session != null && entry.session.getSnapshot().phase != ProtocolSessionPhase.Authenticated)
                throw ServiceAccessException(PluginFailureCode.Unauthorized)
            val operation = entry.start ?: entry.resources.resources.launch { currentCoroutineContext().ensureActive(); entry.controller.start() }.also { entry.start = it }
            entry to operation
        }
        work.awaitCompletion(); return entry.controller.snapshot
    }
    override suspend fun stop(request: BusinessInstanceRequest): BusinessInstanceSnapshot {
        val entry = synchronized(gate) { history[request]?.let { return it }; requireEntry(request) }
        stopEntry(entry).await(); return entry.controller.snapshot
    }
    private fun requireEntry(request: BusinessInstanceRequest): Entry = entries[request.id]?.takeIf { !closing && it.request == request }
        ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val lifetime = SupervisorJob()
        return CoroutineScope(lifetime + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { body() } finally { lifetime.complete() } }
    }
    private fun stopEntry(entry: Entry): Deferred<Unit> = synchronized(gate) {
        entry.stop ?: operation {
            entry.start?.requestCancel(); entry.controller.release(); entry.resources.release()
            synchronized(gate) { entries.remove(entry.request.id); history[entry.request] = entry.controller.snapshot; while (history.size > 64) history.remove(history.keys.first()) }
        }.also { entry.stop = it; it.start() }
    }
    override suspend fun release() {
        val task = synchronized(gate) {
            closing = true; monitor?.requestCancel()
            shutdown ?: operation {
                val current = synchronized(gate) { entries.values.toList() }; val failures = mutableListOf<Throwable>()
                for (entry in current) try { stopEntry(entry).await() } catch (error: Throwable) { failures.add(error) }
                monitor?.let { try { it.awaitCompletion() } catch (_: CancellationException) { } }
                if (failures.isNotEmpty()) throw IllegalStateException("Business instance cleanup incomplete", failures.first()).apply { failures.drop(1).forEach(::addSuppressed) }
            }.also { shutdown = it }
        }
        task.start(); task.await()
    }
    private class Entry(val controller: BusinessInstanceController, val resources: IChildResourceScope, val owner: PluginInstanceId, val session: ProtocolSessionOwner?) {
        val request = controller.snapshot.let { BusinessInstanceRequest(it.id, it.scope, it.generation) }
        var start: IOwnedWork? = null; var stop: Deferred<Unit>? = null
    }
}
