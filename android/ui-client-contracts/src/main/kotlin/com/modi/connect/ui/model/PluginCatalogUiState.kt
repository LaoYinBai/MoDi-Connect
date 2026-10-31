package com.modi.connect.ui.model

enum class PluginRiskReviewStatus { UNAVAILABLE, NOT_REVIEWED, NO_KNOWN_RISK, RISK_DETECTED, REJECTED, INCOMPLETE }
enum class PluginIsolationSupport { UNVERIFIED, NOT_PROVIDED, SUPPORTED }

/** Host-provided evidence, not self-attested package claims. These three guarantees are independent. */
data class PluginSafetyUiState(
    val status: PluginRiskReviewStatus,
    val coverage: String,
    val ruleVersion: String,
    val findings: List<String> = emptyList(),
    val installationIsolation: PluginIsolationSupport = PluginIsolationSupport.UNVERIFIED,
    val resourceOwnership: PluginIsolationSupport = PluginIsolationSupport.UNVERIFIED,
    val maliciousCodeIsolation: PluginIsolationSupport = PluginIsolationSupport.NOT_PROVIDED,
)
data class PluginEntryUiState(
    val id: String,
    val displayName: String,
    val lifecycle: String,
    val protectedCore: Boolean = false,
    val pendingRestart: Boolean = false,
    val dependencyImpact: List<String> = emptyList(),
    val errorCode: String? = null,
    val safety: PluginSafetyUiState? = null,
)
data class PluginCatalogUiState(
    val entries: List<PluginEntryUiState> = emptyList(),
    val externalManagementAvailable: Boolean = false,
    val capabilityMessage: String = "外部插件管理尚未接入当前宿主",
)
