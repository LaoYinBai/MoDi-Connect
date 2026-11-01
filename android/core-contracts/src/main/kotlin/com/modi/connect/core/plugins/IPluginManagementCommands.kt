package com.modi.connect.core.plugins

import kotlinx.coroutines.flow.StateFlow
import java.util.Collections

/** Immutable host projection. No inventory paths, loader, mutable registry or execution authority. */
class PluginCatalogEntry(val id: String, val version: String, val publisher: String,
    val protectedCore: Boolean, val lifecycle: String, val enabled: Boolean, val pendingRestart: Boolean,
    val errorCode: String?, val review: PluginImportReview?)
class PluginCatalogSnapshot(entries: List<PluginCatalogEntry>, val managementAvailable: Boolean) {
    val entries: List<PluginCatalogEntry> = Collections.unmodifiableList(ArrayList(entries))
}

/** Selected trusted UI/platform only, not an ordinary published service for third-party role claims. */
interface IPluginManagementCommands : IHostControl {
    val snapshots: StateFlow<PluginCatalogSnapshot>
    suspend fun setEnabled(id: String, enabled: Boolean): PluginImportResult
    suspend fun uninstall(id: String): PluginImportResult
}
