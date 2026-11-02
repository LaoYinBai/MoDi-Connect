package com.modi.connect.platform.runtime

import android.content.Context
import com.modi.connect.core.plugins.*
import com.modi.connect.pluginhosting.*
import com.modi.connect.runtime.*
import com.modi.connect.core.protocols.IProtocolControl
import com.modi.connect.pluginhosting.PluginCompanionCoordinator
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.File
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** Native package loading and trusted management. Same-UID DEX is not a malicious-code sandbox. */
internal class AndroidPluginBackend(context: Context, profile: File, private val host: PluginRuntimeHost, protocol: IProtocolControl, private val transports: com.modi.connect.sessions.TransportRuntime) : IPluginManagementCommands {
    private val context = context.applicationContext
    private val inventory = PluginInventoryStore(File(profile, "nextcore2/plugins"), "android-dex")
    private val owner = SupervisorJob()
    private val scope = CoroutineScope(owner + Dispatchers.IO)
    private val commands = Mutex()
    private val closing = AtomicBoolean()
    private val evidence = mutableMapOf<PluginId, PackageRiskReview>()
    private val restoreFailures = java.util.concurrent.ConcurrentHashMap<PluginId, String>()
    private val observable = MutableStateFlow(PluginCatalogSnapshot(emptyList(), true))
    override val snapshots = observable.asStateFlow()
    private val manager = PluginInstallationManager(host, inventory, { packageSnapshot ->
        val policy = PluginAdmissionPolicy(PluginApiMetadata.version, host.declarations,
            host.snapshots.filter { it.protectedCore }.map { it.id }.toSet(), emptySet(), emptySet())
        require(policy.check(packageSnapshot.packageSnapshot.declaration.manifest).isEmpty()) { "Admission rejected" }
    }, ::definition)
    val imports = PluginImportCoordinator(inventory, manager, { DexPackageRiskReviewer.review(this.context, it) }, reviewChanged = { id, review ->
        synchronized(evidence) { if (id != null) evidence[id] = review }; publish()
    })
    val companions = PluginCompanionCoordinator(protocol::isCurrentAuthenticated, imports::reviewScopedSource, imports::confirmInstall,
        getLocalCapabilities = {
            val active = host.snapshots.filter { it.state == PluginRuntimeState.Initialized && it.failure == null }.map { it.id }.toSet()
            host.declarations.filter { it.id in active }.flatMap { it.providedServices.filterNotNull() }
        })
    val companionExchange = PluginCompanionExchange(companions, protocol::isCurrentAuthenticated)
    init { scope.launch { host.snapshotChanges.collect { publish() } } }

    suspend fun restoreAndInitialize() = withContext(Dispatchers.IO) {
        val selected = mutableListOf<Pair<PreparedPluginPackage, Boolean>>()
        val ids = try { inventory.selectionIds() } catch (error: Exception) {
            restoreFailures[PluginId.parse("modi.inventory")] = error.javaClass.simpleName; emptyList()
        }
        for (id in ids) {
            try {
                val candidate = requireNotNull(inventory.readSelectedPackage(id))
                require(host.snapshots.none { it.id == id && it.protectedCore } && selected.size + host.declarations.size < 128)
                require(inventory.readOperation(id)?.stage in setOf(PluginInstallStage.Committed, PluginInstallStage.PendingRestart)) { "Recovery required" }
                val review = DexPackageRiskReviewer.review(context, candidate)
                require(inventory.hasCurrentApproval(id, review)) { "Current review needs confirmation" }
                synchronized(evidence) { evidence[id] = review }
                selected.add(candidate to inventory.desiredEnabled(id))
            } catch (error: Exception) { restoreFailures[id] = error.javaClass.simpleName }
        }
        var changed: Boolean
        do {
            changed = false
            val available = host.declarations + selected.filter { it.second }.map { it.first.packageSnapshot.declaration.manifest }
            for (item in selected.toList()) {
                val declaration = item.first.packageSnapshot.declaration.manifest
                val environment = if (item.second) available else host.declarations + selected.map { it.first.packageSnapshot.declaration.manifest }
                val policy = PluginAdmissionPolicy(PluginApiMetadata.version, environment,
                    host.snapshots.filter { it.protectedCore }.map { it.id }.toSet(), emptySet(), emptySet())
                if (policy.check(declaration).isNotEmpty()) {
                    restoreFailures[declaration.id] = "AdmissionRejected"; selected.remove(item); changed = true
                }
            }
        } while (changed)
        for ((candidate, enabled) in selected) {
            if (!enabled && PluginRole.Transport in candidate.packageSnapshot.declaration.manifest.roles) continue
            try { host.registerExternal(definition(candidate), enabled) }
            catch (error: Exception) { restoreFailures[candidate.packageSnapshot.declaration.manifest.id] = error.javaClass.simpleName }
        }
        host.initialize(); publish()
    }

    private fun definition(prepared: PreparedPluginPackage): HostPluginDefinition {
        val declaration = prepared.packageSnapshot.declaration
        val image = declaration.files.single { it.path.endsWith(".jar") }
        val bytes = File(prepared.inventoryDirectory, "payload/${image.path}").readBytes()
        val digest = java.security.MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
        require(bytes.size.toLong() == image.size && digest.equals(image.sha256, true))
        var loaded: LoadedDexPlugin? = null
        return HostPluginDefinition(declaration.manifest,
            { DexPluginLoader.load(context, declaration.manifest.id, declaration.manifest.version, bytes, image.sha256, declaration.entryType)
                .also { loaded = it }.plugin },
            { loaded?.releaseImplementation() }, { loaded?.release() },
            { plugin, pluginContext -> transports.attach(declaration.manifest, plugin, pluginContext) })
    }

    override suspend fun setEnabled(id: String, enabled: Boolean) = command {
        val key = PluginId.parse(id)
        require(host.snapshots.none { it.id == key && it.protectedCore }) { "Core is protected" }
        val selected = inventory.readSelection(key)
        require(host.declarations.none { it.id == key && PluginRole.Transport in it.roles } &&
            (selected == null || PluginRole.Transport !in requireNotNull(inventory.readSelectedPackage(key)).packageSnapshot.declaration.manifest.roles)) {
            "Transport changes require restart; hot toggles are forbidden"
        }
        if (!enabled && selected != null) inventory.setDesiredEnabled(key, selected.packageSha256, false)
        if (enabled) host.activateExternal(key) else host.deactivateExternal(key)
        if (enabled && selected != null) inventory.setDesiredEnabled(key, selected.packageSha256, true)
        PluginImportResult.success("已完成")
    }
    override suspend fun uninstall(id: String) = command {
        manager.uninstall(PluginId.parse(id)); PluginImportResult.success("移除请求已完成，数据仍保留；传输插件重启后生效")
    }
    private suspend fun command(body: suspend () -> PluginImportResult): PluginImportResult = withContext(Dispatchers.IO) {
        commands.withLock {
            if (closing.get()) return@withLock PluginImportResult.rejected("PLUGIN_MANAGEMENT_CLOSED", "插件管理正在关闭")
            try { body() }
            catch (cancelled: CancellationException) { throw cancelled }
            catch (_: Exception) { PluginImportResult.rejected("PLUGIN_MANAGEMENT_REJECTED", "操作未完成，请检查依赖、保护、重启或恢复状态") }
            finally { publish() }
        }
    }
    private fun publish() {
        try {
            val states = host.snapshots.associateBy { it.id }; val declarations = host.declarations.associateBy { it.id }
            var inventoryReadable = true
            val selectedIds = try { inventory.selectionIds() } catch (_: Exception) { inventoryReadable = false; emptyList() }
            val ids = (selectedIds + states.keys).distinct().sortedBy { it.value }
            val entries = ids.map { id ->
                try {
                    val state = states[id]; val selected = if (state?.protectedCore == true) null else inventory.readSelection(id); val declaration = declarations[id]
                    val review = synchronized(evidence) { evidence[id] }?.takeIf { it.packageSha256 == selected?.packageSha256 }
                    val safety = review?.let { PluginImportReview(UUID(0, 0), id.value, selected!!.version, selected.publisher, selected.source,
                        it.packageSha256, PluginReviewDisposition.valueOf(it.status.name), it.coverage, it.ruleVersion, it.findings,
                        declaration?.requestedPermissions.orEmpty(), false) }
                    val pending = state?.protectedCore != true && inventory.readOperation(id)?.stage in setOf(PluginInstallStage.PendingRestart, PluginInstallStage.RemovalPendingRestart)
                    PluginCatalogEntry(id.value, selected?.version ?: declaration?.version ?: "unknown", selected?.publisher ?: declaration?.publisher ?: "unknown",
                        state?.protectedCore == true, state?.state?.name ?: "NotLoaded", state?.state == PluginRuntimeState.Initialized,
                        pending, (if (state?.protectedCore == true) null else restoreFailures[id]) ?: state?.failure?.code?.name, safety)
                } catch (_: Exception) { PluginCatalogEntry(id.value, "unknown", "unknown", states[id]?.protectedCore == true,
                    "RecoveryRequired", false, false, "INVENTORY_INVALID", null) }
            }
            observable.value = PluginCatalogSnapshot(entries, !closing.get() && inventoryReadable)
        } catch (_: Exception) { observable.value = PluginCatalogSnapshot(emptyList(), false) }
    }
    suspend fun shutdown() {
        closing.set(true); companionExchange.shutdown(); companions.shutdown(); imports.shutdown()
        commands.withLock { owner.cancel() }; owner.join()
    }
}
