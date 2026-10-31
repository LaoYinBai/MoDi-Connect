package com.modi.connect.ui.profile

import org.junit.Assert.assertEquals
import org.junit.Test

class ProfileContentTextTest {
    @Test
    fun profileMarkdownBecomesReadableDialogText() {
        val rendered = ProfileContentText.fromMarkdown("# 标题\n\n## 小节\n\n- 条目\n\n[官网](https://modiconnect.cn)")
        assertEquals("标题\n\n小节\n\n• 条目\n\n官网（https://modiconnect.cn）", rendered)
    }
}
