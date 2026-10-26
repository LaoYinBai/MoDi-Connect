package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

class PluginRecoveryRequiredException : IllegalStateException("Prior lifecycle was interrupted or cleanup is unconfirmed; reconcile owned resources before retry")
data class PluginInstallationResult(val id: PluginId, val version: String, val pendingRestart: Boolean)

/** Trusted host control service, not plugin SDK. Mandatory admission, no scripts, no automatic rollback/restart. */
class PluginInstallationManager(private val host: PluginRuntimeHost, private val store: PluginInventoryStore,
    private val admission: suspend (PreparedPluginPackage) -> Unit,
    private val definitionFactory: (PreparedPluginPackage) -> HostPluginDefinition) {
    private val gates = mutableMapOf<PluginId, Mutex>()
    private fun gate(id: PluginId) = synchronized(gates) {
        gates[id] ?: run { check(gates.size < 128); Mutex().also { gates[id] = it } }
    }
    suspend fun install(packageSnapshot: VerifiedPluginPackage, source: PluginSource, review: PackageRiskReview): PluginInstallationResult = withContext(Dispatchers.IO) {
        val id = packageSnapshot.declaration.manifest.id
        gate(id).withLock {
            store.beginOperation(id).use {
                rejectProtected(id); requireRecoveryResolved(id)
                review.requireBoundTo(packageSnapshot.sha256)
                require(review.status == PackageRiskStatus.NoKnownRisk) { "Risk review is unavailable/incomplete or requires a separate decision" }
                val candidate = store.prepare(packageSnapshot, source)
                admission(candidate); currentCoroutineContext().ensureActive()
                val prior = store.readSelectedPackage(id)
                val previousHash = prior?.packageSnapshot?.sha256
                val record = PluginInstallOperation(1, id.value, previousHash, packageSnapshot.sha256, PluginInstallStage.Prepared)
                store.writeOperation(record)
                if (PluginRole.Transport in packageSnapshot.declaration.manifest.roles ||
                    prior?.packageSnapshot?.declaration?.manifest?.roles?.contains(PluginRole.Transport) == true) {
                    store.writeOperation(record.copy(stage = PluginInstallStage.PendingRestart))
                    store.commitSelection(candidate, previousHash)
                    return@withContext PluginInstallationResult(id, packageSnapshot.declaration.manifest.version, true)
                }
                val definition = definitionFactory(candidate)
                require(definition.manifest === candidate.packageSnapshot.declaration.manifest) { "Definition must use the reviewed immutable declaration" }
                if (host.snapshots.any { it.id == id }) {
                    store.writeOperation(record.copy(stage = PluginInstallStage.Stopping))
                    try { withContext(NonCancellable) { host.deactivateExternal(id) } }
                    catch (error: Exception) { store.writeOperation(record.copy(stage = PluginInstallStage.StopFailed)); throw error }
                    store.writeOperation(record.copy(stage = PluginInstallStage.OldStopped))
                }
                currentCoroutineContext().ensureActive()
                var registered = false
                try {
                    host.replaceReleasedExternal(definition); registered = true
                    store.writeOperation(record.copy(stage = PluginInstallStage.Activating))
                    host.activateExternal(id)
                    store.writeOperation(record.copy(stage = PluginInstallStage.ReadyToCommit))
                    store.commitSelection(candidate, previousHash)
                    PluginInstallationResult(id, packageSnapshot.declaration.manifest.version, false)
                } catch (error: Exception) {
                    withContext(NonCancellable) {
                        try {
                            if (registered) host.deactivateExternal(id)
                            store.writeOperation(record.copy(stage = PluginInstallStage.ActivationFailed))
                        } catch (_: Exception) { store.writeOperation(record.copy(stage = PluginInstallStage.CleanupFailed)) }
                    }
                    throw error
                }
            }
        }
    }
    suspend fun uninstall(id: PluginId) = withContext(Dispatchers.IO) {
        gate(id).withLock {
            store.beginOperation(id).use {
                rejectProtected(id); requireRecoveryResolved(id)
                val selected = store.readSelectedPackage(id) ?: return@withContext
                check(PluginRole.Transport !in selected.packageSnapshot.declaration.manifest.roles) { "Transport removal requires restart" }
                val record = PluginInstallOperation(1, id.value, selected.packageSnapshot.sha256, selected.packageSnapshot.sha256, PluginInstallStage.Stopping)
                store.writeOperation(record)
                try {
                    withContext(NonCancellable) {
                        if (host.snapshots.any { it.id == id }) host.deactivateExternal(id)
                        host.removeReleasedExternal(id)
                        store.writeOperation(record.copy(stage = PluginInstallStage.ReadyToRemove))
                        store.removeSelection(id, selected.packageSnapshot.sha256)
                    }
                } catch (error: Exception) { store.writeOperation(record.copy(stage = PluginInstallStage.StopFailed)); throw error }
            }
        }
    }
    private fun rejectProtected(id: PluginId) {
        require(host.snapshots.none { it.id == id && it.protectedCore }) { "Protected core cannot be replaced/removed" }
    }
    private fun requireRecoveryResolved(id: PluginId) {
        if (store.readOperation(id)?.stage in listOf(PluginInstallStage.Stopping, PluginInstallStage.Activating,
                PluginInstallStage.StopFailed, PluginInstallStage.CleanupFailed, PluginInstallStage.ReadyToCommit))
            throw PluginRecoveryRequiredException()
    }
}
