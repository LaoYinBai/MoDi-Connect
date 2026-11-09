package com.modi.connect.platform.runtime

import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.ProtocolSessionPhase
import com.modi.connect.runtime.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*

/** Single-active product policy outside minimal Runtime. Prepare reserves an exact Session. Native
 * preparation may await permission/FGS; Stop releases only this intent/business, never the Session. */
internal class ProductBusinessPlugin(private val getHost: () -> PluginRuntimeHost, private val channels: BusinessChannelServicesPlugin,
    private val business: PluginId, private val prepareNative: (suspend (BusinessInstanceRequest, IResourceScope) -> Unit)? = null,
    private val prepareIntent: ((BusinessInstanceRequest, IResourceScope) -> Unit)? = null) : IPlugin {
    companion object {
        fun declaration(business: PluginId, nativeDependencies: List<PluginId> = emptyList()) = PluginManifest(PluginId.parse("builtin.audio.client"), "modi.core", "0.1.0", "^0.1.20",
            roles = listOf(PluginRole.CoreService), packageDependencies = listOf(PackageDependency(business, "*"), PackageDependency(PluginId.parse("core.channels"), "*")) + nativeDependencies.map { PackageDependency(it, "*") })
    }
    private var loadId: PluginInstanceId? = null
    private val gate = Any(); private var resources: IResourceScope? = null; private var monitor: IOwnedWork? = null
    private var current: Entry? = null; private var closing = false; private var shutdown: Deferred<Unit>? = null
    private var last: BusinessInstanceSnapshot? = null; private var error: PluginFailure? = null
    val snapshot get() = synchronized(gate) { current?.controller?.snapshot ?: last }
    val failure get() = synchronized(gate) { error }
    val prepared get() = synchronized(gate) { current?.request }
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive(); loadId = context.instanceId; resources = context.resources; context.resources.defer { release() }
        monitor = context.resources.launch {
            while (currentCoroutineContext().isActive) {
                delay(250)
                val entry = synchronized(gate) { current } ?: continue
                if (entry.stop != null) continue
                if (entry.session.getSnapshot().phase != ProtocolSessionPhase.Authenticated || entry.openingFailure != null ||
                    entry.controller.snapshot.state in listOf(BusinessInstanceState.StartFailed, BusinessInstanceState.StopFailed)) {
                    synchronized(gate) { if (error == null) error = PluginFailure(PluginFailureCode.Unavailable, "Product business or Session ended") }
                    try { stopEntry(entry).await() }
                    catch (cancelled: CancellationException) { currentCoroutineContext().ensureActive(); synchronized(gate) { error = PluginFailure(PluginFailureCode.CleanupIncomplete, cancelled.javaClass.simpleName) } }
                    catch (cleanup: Exception) { synchronized(gate) { error = PluginFailure(PluginFailureCode.CleanupIncomplete, cleanup.javaClass.simpleName) } }
                }
            }
        }
    }
    suspend fun prepare(session: ProtocolSessionOwner): BusinessInstanceRequest {
        var created: Entry? = null; var child: IChildResourceScope? = null
        try {
            return synchronized(gate) {
                if (closing || resources == null || current != null) throw ServiceAccessException(PluginFailureCode.Unavailable)
                val snapshot = session.getSnapshot()
                if (snapshot.phase != ProtocolSessionPhase.Authenticated) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                val host = getHost(); val manifest = host.declarations.single { it.id == business }
                if (manifest.remoteRequirements.filterNotNull().any { requirement -> snapshot.peerCapabilities.count { it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion) } != 1 })
                    throw ServiceAccessException(PluginFailureCode.DependencyMissing)
                val scope = resources!!.createChild(); child = scope
                val controller = host.createBusiness(business, BusinessScope.forPeer(snapshot.binding.expectedPeer))
                val entry = Entry(controller, session, scope); created = entry; current = entry; error = null
                entry.binding = channels.bind(host.snapshots.single { it.id == business }.instanceId, entry.request, session)
                scope.resources.defer { entry.binding?.close() }; scope.resources.defer { controller.release() }
                prepareIntent?.invoke(entry.request, scope.resources)
                entry.request
            }
        } catch (opening: Throwable) {
            withContext(NonCancellable) {
                try { val entry = created; if (entry != null) stopEntry(entry).await() else child?.release() }
                catch (cleanup: Throwable) { cleanup.addSuppressed(opening); throw cleanup }
            }
            throw opening
        }
    }
    /** Synchronous native launch admission only; no await or UI ownership is granted. */
    fun <T> runWhilePrepared(request: BusinessInstanceRequest, action: () -> T): T = synchronized(gate) {
        val entry = current
        if (closing || entry?.request != request || entry.stop != null || loadId?.let { getHost().isCurrentPlugin(it) } != true ||
            entry.session.getSnapshot().phase != ProtocolSessionPhase.Authenticated) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        action()
    }
    fun isCurrentPrepared(request: BusinessInstanceRequest): Boolean = runCatching { runWhilePrepared(request) { true } }.getOrDefault(false)
    fun requestStopPrepared(request: BusinessInstanceRequest, reason: PluginFailure) {
        val entry = synchronized(gate) { current?.takeIf { it.request == request }?.also { if (!closing && it.stop == null) error = reason } } ?: return
        stopEntry(entry) // Retained by exact entry; a late callback cannot stop its replacement.
    }
    suspend fun startPrepared(request: BusinessInstanceRequest) {
        val work = synchronized(gate) {
            val entry = current
            if (closing || entry?.request != request || entry.stop != null) throw ServiceAccessException(PluginFailureCode.Unauthorized)
            entry.opening ?: entry.scope.resources.launch {
                try {
                    if (entry.session.getSnapshot().phase != ProtocolSessionPhase.Authenticated) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    prepareNative?.invoke(request, entry.scope.resources)
                    currentCoroutineContext().ensureActive(); entry.controller.start(); currentCoroutineContext().ensureActive()
                } catch (opening: Throwable) { entry.openingFailure = opening; throw opening }
            }.also { entry.opening = it }
        }
        work.awaitCompletion() // Cancellation ends this wait; the host intent remains owned until explicit Stop.
    }
    suspend fun stopPrepared(request: BusinessInstanceRequest) {
        val entry = synchronized(gate) { current?.takeIf { it.request == request } }
        if (entry != null) stopEntry(entry).await()
    }
    suspend fun stop() { val entry = synchronized(gate) { current }; if (entry != null) stopEntry(entry).await() }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { body() } finally { root.complete() } }
    }
    private fun stopEntry(entry: Entry): Deferred<Unit> = synchronized(gate) {
        entry.stop ?: operation {
            try {
                entry.opening?.requestCancel()
                entry.controller.release() // Cancels/joins actual business before intent/FGS disposal.
                entry.scope.release(); entry.binding?.close()
                synchronized(gate) { last = entry.controller.snapshot; if (current === entry) current = null }
            } catch (cleanup: Throwable) {
                synchronized(gate) { error = PluginFailure(PluginFailureCode.CleanupIncomplete, "product-business:${cleanup.javaClass.simpleName}") }; throw cleanup
            }
        }.also { entry.stop = it; it.start() }
    }
    override suspend fun release() {
        val task = synchronized(gate) {
            closing = true
            shutdown ?: operation {
                monitor?.requestCancel(); stop()
                try { monitor?.awaitCompletion() } catch (_: CancellationException) { }
            }.also { shutdown = it; it.start() }
        }
        task.await()
    }
    private class Entry(val controller: BusinessInstanceController, val session: ProtocolSessionOwner, val scope: IChildResourceScope) {
        val request = controller.snapshot.let { BusinessInstanceRequest(it.id, it.scope, it.generation) }
        var binding: AutoCloseable? = null; var opening: IOwnedWork? = null; @Volatile var openingFailure: Throwable? = null
        var stop: Deferred<Unit>? = null
    }
}
