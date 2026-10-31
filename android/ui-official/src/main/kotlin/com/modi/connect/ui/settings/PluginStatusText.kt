package com.modi.connect.ui.settings

import com.modi.connect.ui.model.*

internal fun pluginCatalogText(catalog: PluginCatalogUiState): String = buildString {
    appendLine(catalog.capabilityMessage)
    for (entry in catalog.entries) {
        appendLine(); appendLine(entry.displayName); appendLine(entry.lifecycle)
        if (entry.protectedCore) appendLine("核心插件不可禁用或卸载")
        if (entry.pendingRestart) appendLine("更改将在重启后生效")
        entry.errorCode?.let { appendLine(it) }
        entry.dependencyImpact.forEach { appendLine(it) }
        val safety = entry.safety
        appendLine(when (safety?.status) {
            PluginRiskReviewStatus.NO_KNOWN_RISK -> "未发现已知风险"
            PluginRiskReviewStatus.RISK_DETECTED -> "发现风险"
            PluginRiskReviewStatus.REJECTED -> "审查拒绝"
            PluginRiskReviewStatus.INCOMPLETE -> "风险审查未完成"
            PluginRiskReviewStatus.NOT_REVIEWED -> "尚未审查"
            else -> "尚未取得风险审查证据"
        })
        if (!safety?.coverage.isNullOrBlank()) appendLine("范围：${safety?.coverage}")
        if (!safety?.ruleVersion.isNullOrBlank()) appendLine("规则：${safety?.ruleVersion}")
        safety?.findings?.forEach { appendLine(it) }
        appendLine("安装隔离：${support(safety?.installationIsolation)}")
        appendLine("受管资源归属：${support(safety?.resourceOwnership)}")
        appendLine("恶意代码安全隔离：${support(safety?.maliciousCodeIsolation)}")
    }
    appendLine(); append("风险审查不代表插件绝对安全，安装隔离与资源归属不等于恶意代码安全隔离。")
}
private fun support(value: PluginIsolationSupport?): String = when (value) {
    PluginIsolationSupport.SUPPORTED -> "支持"
    PluginIsolationSupport.NOT_PROVIDED -> "未提供"
    else -> "未验证"
}
