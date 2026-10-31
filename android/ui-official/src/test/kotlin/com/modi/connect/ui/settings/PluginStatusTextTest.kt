package com.modi.connect.ui.settings

import com.modi.connect.ui.model.*
import org.junit.Assert.*
import org.junit.Test

class PluginStatusTextTest {
    @Test fun `unavailable host does not advertise plugin installation or sandbox`() {
        val text = pluginCatalogText(PluginCatalogUiState())
        assertTrue(text.contains("尚未接入")); assertTrue(text.contains("不代表"))
    }
    @Test fun `review lifecycle dependency and independent isolation evidence are explicit`() {
        val state = PluginCatalogUiState(entries = listOf(PluginEntryUiState(
            "community.example", "示例", "等待重启", pendingRestart = true,
            dependencyImpact = listOf("依赖未就绪"), errorCode = "DEPENDENCY_MISSING",
            safety = PluginSafetyUiState(PluginRiskReviewStatus.NO_KNOWN_RISK, "元数据", "rule-1", listOf("未检查原生代码"),
                PluginIsolationSupport.SUPPORTED, PluginIsolationSupport.SUPPORTED, PluginIsolationSupport.NOT_PROVIDED)
        )))
        val text = pluginCatalogText(state)
        for (expected in listOf("未发现已知风险", "元数据", "未检查原生代码", "重启", "依赖未就绪", "DEPENDENCY_MISSING", "恶意代码安全隔离：未提供"))
            assertTrue(expected, text.contains(expected))
        assertFalse(text.contains("绝对安全：支持"))
    }
}
