package com.modi.connect.core.plugins

import java.util.Collections
import java.util.UUID

enum class PluginReviewDisposition { NotReviewed, NoKnownRisk, RiskDetected, Rejected, Incomplete }

/** Static review data, never execution authority. Collections are detached immutable snapshots. */
class PluginImportReview(val requestId: UUID, val pluginId: String, val version: String, val publisher: String,
    val source: String, val packageSha256: String, val status: PluginReviewDisposition,
    val coverage: String, val ruleVersion: String, findings: List<String>, requestedPermissions: List<String>,
    val requiresRestart: Boolean) {
    val findings: List<String> = Collections.unmodifiableList(ArrayList(findings))
    val requestedPermissions: List<String> = Collections.unmodifiableList(ArrayList(requestedPermissions))
    val provesMaliciousCodeIsolation: Boolean get() = false
}

class PluginImportResult private constructor(val isSuccess: Boolean, val code: String?, val message: String) {
    companion object {
        fun success(message: String) = PluginImportResult(true, null, message)
        fun rejected(code: String, message: String) = PluginImportResult(false, code, message)
    }
}

/** Supplied to the selected trusted UI/platform only. A package's role does not grant this control port. */
interface IPluginImportCommands : IHostControl {
    suspend fun reviewLocalPackage(packageBytes: ByteArray): PluginImportReview
    suspend fun reviewSource(source: String): PluginImportReview
    suspend fun confirmInstall(requestId: UUID, accepted: Boolean): PluginImportResult
}
