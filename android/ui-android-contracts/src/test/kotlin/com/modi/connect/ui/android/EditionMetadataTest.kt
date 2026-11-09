package com.modi.connect.ui.android
import com.modi.connect.core.plugins.IHostControl
import com.modi.connect.update.*
import org.junit.Assert.*
import org.junit.Test
class EditionMetadataTest {
    @Test fun `optional edition types exist without an updater implementation and commands remain host only`() {
        assertTrue(IHostControl::class.java.isAssignableFrom(IEditionUpdateCapability::class.java))
        assertTrue(IAndroidUiPlatform::class.java.isAssignableFrom(IEditionAndroidUiPlatform::class.java))
        assertNull(AndroidUpdateUiState().available)
    }
}
