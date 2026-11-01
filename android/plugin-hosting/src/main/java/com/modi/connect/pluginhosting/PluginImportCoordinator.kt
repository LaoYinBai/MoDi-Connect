package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** Trusted UI control port, never general package authority. Review stages bytes but does not load code. */
class PluginImportCoordinator(private val store: PluginInventoryStore, private val manager: PluginInstallationManager,
    private val reviewer: (PreparedPluginPackage) -> PackageRiskReview, private val now: () -> Long = System::nanoTime,
    private val reviewChanged: (PluginId?, PackageRiskReview) -> Unit = { _, _ -> }, sources: PluginSourceMetadataClient? = null)
    : IPluginImportCommands {
    private val gate = Mutex()
    private val closing = AtomicBoolean()
    private val stopping = CompletableDeferred<Unit>()
    private val stopGate = Any()
    private var stop: Deferred<Unit>? = null
    private val pending = linkedMapOf<UUID, Pending>()
    private var pendingBytes = 0L
    private val sourcesClient = sources ?: PluginSourceMetadataClient()
    private val ownsSources = sources == null
    override suspend fun reviewLocalPackage(packageBytes: ByteArray): PluginImportReview {
        require(packageBytes.size in 1..67108864) { "Plugin archive budget exceeded" }
        return operation {
            removeExpired()
            requireCapacity(packageBytes.size)
            val captured = packageBytes.copyOf()
            val packageSnapshot = VerifiedPluginPackage.read(captured, VerifiedPluginPackage.digest(captured), "android-dex")
            stage(packageSnapshot, PluginSource.parse("local:import"))
        }
    }
    override suspend fun reviewSource(source: String): PluginImportReview = reviewSourceCore(source, null, null)
    /** Native owner control, not a general SDK service. The nonce keeps its revocation condition. */
    suspend fun reviewScopedSource(source: String, isCurrent: () -> Boolean, ownerLifetime: Job): PluginImportReview =
        reviewSourceCore(source, isCurrent, ownerLifetime)
    private suspend fun reviewSourceCore(source: String, isCurrent: (() -> Boolean)?, ownerLifetime: Job?): PluginImportReview = owned(ownerLifetime) { operation {
        val identity = PluginSource.parse(source)
        require(identity.kind != PluginSourceKind.LocalFile) { "Use the local byte import port" }
        removeExpired(); requireCapacity(1)
        check(isCurrent?.invoke() != false) { "Review owner is no longer current" }
        val artifact = sourcesClient.resolve(identity, "android-dex")
        val packageSnapshot = sourcesClient.download(artifact, (67108864 - pendingBytes).toInt())
        stage(packageSnapshot, identity, isCurrent, ownerLifetime)
    } }
    private suspend fun stage(packageSnapshot: VerifiedPluginPackage, source: PluginSource,
        isCurrent: (() -> Boolean)? = null, ownerLifetime: Job? = null): PluginImportReview {
        requireCapacity(packageSnapshot.archiveSize); currentCoroutineContext().ensureActive()
        val prepared = store.prepare(packageSnapshot, source)
        val review = reviewer(prepared); review.requireBoundTo(packageSnapshot.sha256); currentCoroutineContext().ensureActive()
        val id = UUID.randomUUID(); val manifest = packageSnapshot.declaration.manifest
        check(isCurrent?.invoke() != false && ownerLifetime?.isActive != false) { "Review owner is no longer current" }
        pending[id] = Pending(prepared, review, now(), packageSnapshot.archiveSize, isCurrent, ownerLifetime); pendingBytes += packageSnapshot.archiveSize
        notifyReview(null, review)
        return PluginImportReview(id, manifest.id.value, manifest.version, manifest.publisher, source.identity,
            packageSnapshot.sha256, PluginReviewDisposition.valueOf(review.status.name), review.coverage, review.ruleVersion,
            review.findings, manifest.requestedPermissions, PluginRole.Transport in manifest.roles)
    }
    private fun requireCapacity(size: Int) {
        check(pending.size < 4 && pendingBytes + size <= 67108864) { "Complete or cancel an existing review first" }
    }
    override suspend fun confirmInstall(requestId: UUID, accepted: Boolean): PluginImportResult {
        if (closing.get()) return PluginImportResult.rejected("PLUGIN_IMPORT_CLOSED", "插件管理正在关闭")
        return try {
            operation {
                removeExpired()
                val item = pending.remove(requestId) ?: return@operation PluginImportResult.rejected("PLUGIN_REVIEW_EXPIRED", "请重新检查插件后再确认")
                pendingBytes -= item.size
                if (!accepted) return@operation PluginImportResult.success("已取消，未运行插件")
                if (item.ownerLifetime?.isActive == false || item.isCurrent?.invoke() == false)
                    return@operation PluginImportResult.rejected("PLUGIN_REVIEW_SCOPE_REVOKED", "请求所属会话已失效，请重新发起")
                val approval = PackageRiskApproval.acknowledge(item.review)
                val current = reviewer(item.packageSnapshot); approval.requireBoundTo(current)
                val result = owned(item.ownerLifetime) {
                    check(item.isCurrent?.invoke() != false) { "Review owner is no longer current" }
                    manager.install(item.packageSnapshot.packageSnapshot, item.packageSnapshot.source, current, approval)
                }
                notifyReview(result.id, current)
                PluginImportResult.success(if (result.pendingRestart) "重启后生效" else "已安装")
            }
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { PluginImportResult.rejected("PLUGIN_IMPORT_REJECTED", "插件未完成安装，请检查审查、依赖和恢复状态") }
    }
    private suspend fun <T> owned(owner: Job?, body: suspend () -> T): T = coroutineScope {
        if (owner == null) return@coroutineScope body()
        check(owner.isActive) { "Review owner is no longer active" }
        val handle = owner.invokeOnCompletion { cancel(CancellationException("Review owner ended")) }
        try { body() } finally { handle.dispose() }
    }
    private suspend fun <T> operation(body: suspend () -> T): T = coroutineScope {
        val cancellation = stopping.invokeOnCompletion { cancel() }
        try { withContext(Dispatchers.IO) { gate.withLock { check(!closing.get()) { "Plugin manager is closing" }; body() } } }
        finally { cancellation.dispose() }
    }
    private fun removeExpired() {
        val expired = pending.filterValues { now() - it.created >= 600_000_000_000L }.keys.toList()
        expired.forEach { id -> pendingBytes -= pending.getValue(id).size; pending.remove(id) }
    }
    private fun notifyReview(id: PluginId?, review: PackageRiskReview) {
        try { reviewChanged(id, review) } catch (_: Exception) { /* Observer does not decide lifecycle success. */ }
    }
    suspend fun shutdown() {
        val task = synchronized(stopGate) {
            closing.set(true)
            stop ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try { stopping.complete(Unit); gate.withLock { pending.clear(); pendingBytes = 0 }; if (ownsSources) sourcesClient.close() }
                    finally { root.complete() }
                }.also { stop = it }
            }
        }
        task.start(); task.await()
    }
    private data class Pending(val packageSnapshot: PreparedPluginPackage, val review: PackageRiskReview, val created: Long, val size: Int,
        val isCurrent: (() -> Boolean)? = null, val ownerLifetime: Job? = null)
}
