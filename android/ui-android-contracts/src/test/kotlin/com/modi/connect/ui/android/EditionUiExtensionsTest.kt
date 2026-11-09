package com.modi.connect.ui.android

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.lang.reflect.Proxy

class EditionUiExtensionsTest {
    @Test fun `a bare public platform remains usable without private edition services`() = runBlocking {
        val platform = Proxy.newProxyInstance(IAndroidUiPlatform::class.java.classLoader,
            arrayOf(IAndroidUiPlatform::class.java)) { _, _, _ -> error("No native call expected") } as IAndroidUiPlatform
        val updates = platform.editionUpdatesOrUnavailable()
        assertFalse(updates.officialUpdatesEnabled)
        assertEquals("UPDATE_SERVICE_UNAVAILABLE", updates.state.value.errorCode)
        assertTrue(updates.check(false).contains("未提供"))
        assertTrue(runCatching { updates.download() }.isFailure)
    }
}
