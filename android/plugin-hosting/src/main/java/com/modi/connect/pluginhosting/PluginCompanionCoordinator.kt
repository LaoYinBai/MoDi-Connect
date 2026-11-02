package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.ProtocolSessionBinding
import com.modi.connect.runtime.PluginVersionRange
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Collections
import java.util.UUID

/** Native application management, not a wire codec or an ordinary plugin service. */
class PluginCompanionCoordinator(
    private val isCurrentAuthenticated: (ProtocolSessionBinding) -> Boolean,
    private val reviewSource: suspend (String, () -> Boolean, Job) -> PluginImportReview,
    private val confirm: suspend (UUID, Boolean) -> PluginImportResult,
    private val now: () -> Long = System::nanoTime,
    private val getLocalCapabilities: (() -> List<ProvidedService>)? = null,
) : IPluginCompanionCommands {
    private val gate = Any()
    private val entries = linkedMapOf<UUID, Entry>()
    private var closing = false
    private var stop: Deferred<Unit>? = null
    suspend fun receive(requestId: UUID, binding: ProtocolSessionBinding, pluginId: PluginId, source: String,
        requirements: List<RemoteCapabilityRequirement>): PluginCompanionSnapshot {
        currentCoroutineContext().ensureActive()
        check(isCurrentAuthenticated(binding)) { "A current authenticated session is required" }
        val identity = PluginSource.parse(source)
        require(identity.kind != PluginSourceKind.LocalFile && requestId != UUID(0, 0) && requirements.size in 1..32 &&
            requirements.all { it.companionPlugin == pluginId && PluginVersionRange.isValidRange(it.contractRange) })
        val captured = requirements.toList()
        val local = getLocalCapabilities?.invoke().orEmpty()
        val alreadyAvailable = captured.all { requirement -> local.any {
            it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion)
        } }
        return synchronized(gate) {
            check(!closing) { "Companion manager is closing" }
            entries[requestId]?.let {
                val old = it.read()
                require(old.binding == binding && old.pluginId == pluginId && old.source == identity.identity && it.requirements == captured) {
                    "Request identity cannot be rebound"
                }
                return@synchronized old
            }
            // Retain terminal IDs for this host's bounded replay window; never recycle consent.
            check(entries.size < 32) { "Companion request budget exceeded" }
            val snapshot = PluginCompanionSnapshot(requestId, binding, pluginId, identity.identity,
                if (alreadyAvailable) PluginCompanionPhase.Ready else PluginCompanionPhase.AwaitingConsent)
            entries[requestId] = Entry(snapshot, captured, now()); snapshot
        }
    }
    private fun isCurrent(entry: Entry): Boolean = !synchronized(gate) { closing } && entry.lifetime.isActive &&
        now() - entry.created < 600_000_000_000L && isCurrentAuthenticated(entry.read().binding)
    private fun reconcile(entry: Entry): Boolean {
        if (isCurrent(entry)) {
            val phase = entry.read().phase
            if (phase in setOf(PluginCompanionPhase.AwaitingCapability, PluginCompanionPhase.Ready) && getLocalCapabilities != null) {
                val published = getLocalCapabilities.invoke()
                val available = entry.requirements.all { requirement -> published.any { it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion) } }
                entry.transition(phase, if (available) PluginCompanionPhase.Ready else PluginCompanionPhase.AwaitingCapability)
            }
            return true
        }
        entry.end(if (now() - entry.created >= 600_000_000_000L) PluginCompanionPhase.Expired else PluginCompanionPhase.Revoked)
        entry.lifetime.cancel(); return false
    }
    override suspend fun getSnapshots(): List<PluginCompanionSnapshot> {
        val snapshot = synchronized(gate) { check(!closing); entries.values.toList() }
        snapshot.forEach { currentCoroutineContext().ensureActive(); reconcile(it) }
        return Collections.unmodifiableList(snapshot.map { it.read() })
    }
    override suspend fun respond(requestId: UUID, accepted: Boolean): PluginCompanionSnapshot = execute(requestId) { entry ->
        if (!reconcile(entry) || entry.read().phase != PluginCompanionPhase.AwaitingConsent) return@execute
        if (!accepted) { entry.end(PluginCompanionPhase.Declined); entry.lifetime.cancel(); return@execute }
        if (!entry.transition(PluginCompanionPhase.AwaitingConsent, PluginCompanionPhase.Reviewing)) return@execute
        val before = entry.read()
        val review = reviewSource(before.source, { isCurrent(entry) }, entry.lifetime)
        if (review.pluginId != before.pluginId.value || review.source != before.source) {
            withContext(NonCancellable) { confirm(review.requestId, false) }
            entry.end(PluginCompanionPhase.Failed, "COMPANION_PACKAGE_MISMATCH"); entry.lifetime.cancel(); return@execute
        }
        if (reconcile(entry)) entry.transition(PluginCompanionPhase.Reviewing, PluginCompanionPhase.AwaitingConfirmation, review)
    }
    override suspend fun confirmInstall(requestId: UUID, accepted: Boolean): PluginCompanionSnapshot = execute(requestId) { entry ->
        if (!reconcile(entry)) return@execute
        val before = entry.read()
        val review = before.review
        if (before.phase != PluginCompanionPhase.AwaitingConfirmation || review == null) return@execute
        if (!accepted) {
            withContext(NonCancellable) { confirm(review.requestId, false) }
            entry.end(PluginCompanionPhase.Declined); entry.lifetime.cancel(); return@execute
        }
        if (!entry.transition(PluginCompanionPhase.AwaitingConfirmation, PluginCompanionPhase.Installing)) return@execute
        val result = owned(entry) { confirm(review.requestId, true) }
        if (!reconcile(entry)) return@execute
        if (result.isSuccess) {
            entry.transition(PluginCompanionPhase.Installing, PluginCompanionPhase.AwaitingCapability)
            getLocalCapabilities?.let { refreshLocalCapabilities(before.binding, it()) }
        }
        else { entry.end(PluginCompanionPhase.Failed, result.code); entry.lifetime.cancel() }
    }
    /** Native host feed: actual LOCAL active services, never a manifest or an installation acknowledgement.
     * Session owner still has to negotiate BOTH halves before granting any remote business Channel. */
    suspend fun refreshLocalCapabilities(binding: ProtocolSessionBinding, capabilities: List<ProvidedService>) {
        val snapshot = synchronized(gate) { check(!closing); entries.values.toList() }
        snapshot.filter { it.read().binding == binding }.forEach { entry ->
            currentCoroutineContext().ensureActive()
            if (reconcile(entry) && entry.requirements.all { requirement -> capabilities.any {
                it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion)
            } }) entry.transition(PluginCompanionPhase.AwaitingCapability, PluginCompanionPhase.Ready)
        }
    }
    override suspend fun cancel(requestId: UUID): PluginCompanionSnapshot {
        val entry = find(requestId); entry.end(PluginCompanionPhase.Cancelled); entry.lifetime.cancel()
        entry.operation.withLock { }; return entry.read()
    }
    /** Native session owner: revoke first, then drain exactly this binding/generation's operations. */
    suspend fun revokeBinding(binding: ProtocolSessionBinding) {
        // Cleanup may arrive after management shutdown; revocation never admits new work.
        val snapshot = synchronized(gate) { entries.values.filter { it.read().binding == binding } }
        snapshot.forEach { it.end(PluginCompanionPhase.Revoked); it.lifetime.cancel() }
        snapshot.forEach { it.operation.withLock { } }
    }
    private fun find(id: UUID): Entry = synchronized(gate) { check(!closing); requireNotNull(entries[id]) }
    private suspend fun execute(id: UUID, body: suspend (Entry) -> Unit): PluginCompanionSnapshot {
        val entry = find(id)
        entry.operation.withLock {
            try { body(entry) }
            catch (cancelled: CancellationException) {
                entry.end(PluginCompanionPhase.Cancelled); entry.lifetime.cancel()
                currentCoroutineContext().ensureActive() // Propagate caller cancellation, not just owner revocation.
            } catch (_: Exception) { entry.end(PluginCompanionPhase.Failed, "COMPANION_OPERATION_REJECTED"); entry.lifetime.cancel() }
        }
        return entry.read()
    }
    private suspend fun <T> owned(entry: Entry, body: suspend () -> T): T = coroutineScope {
        check(entry.lifetime.isActive)
        val handle = entry.lifetime.invokeOnCompletion { cancel(CancellationException("Companion request ended")) }
        try { body() } finally { handle.dispose() }
    }
    suspend fun shutdown() {
        val task = synchronized(gate) {
            closing = true
            stop ?: run {
                val snapshot = entries.values.toList(); val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        snapshot.forEach { it.end(PluginCompanionPhase.Cancelled); it.lifetime.cancel() }
                        snapshot.forEach { it.operation.withLock { } }
                    } finally { root.complete() }
                }.also { stop = it }
            }
        }
        task.start(); task.await()
    }
    private class Entry(snapshot: PluginCompanionSnapshot, val requirements: List<RemoteCapabilityRequirement>, val created: Long) {
        val lifetime = Job(); val operation = Mutex(); private val sync = Any(); private var snapshot = snapshot
        fun read(): PluginCompanionSnapshot = synchronized(sync) { snapshot }
        fun transition(expected: PluginCompanionPhase, next: PluginCompanionPhase, review: PluginImportReview? = null): Boolean = synchronized(sync) {
            if (snapshot.phase != expected || terminal(snapshot.phase)) false
            else { snapshot = snapshot.copy(phase = next, review = review ?: snapshot.review); true }
        }
        fun end(phase: PluginCompanionPhase, code: String? = null) = synchronized(sync) {
            if (!terminal(snapshot.phase)) snapshot = snapshot.copy(phase = phase, failureCode = code)
        }
        private fun terminal(phase: PluginCompanionPhase) = phase in setOf(PluginCompanionPhase.Declined, PluginCompanionPhase.Cancelled,
            PluginCompanionPhase.Revoked, PluginCompanionPhase.Expired, PluginCompanionPhase.Failed)
    }
}
