package com.modi.connect.ui.runtime

import com.modi.connect.platform.ui.ProjectionRequestRegistry
import com.modi.connect.ui.model.LinkChoice
import org.junit.Assert.*
import org.junit.Test

class ProjectionRequestRegistryTest {
    @Test fun `only the exact issued request can consume or cancel a pending preparation`() {
        val registry = ProjectionRequestRegistry<Any>(); val target = LinkStartRequest(LinkChoice.HOME, 3)
        val first = Any(); val other = Any(); registry.register(first, target)
        assertNull(registry.take(other)); assertFalse(registry.cancel(other))
        assertEquals(target, registry.take(first)); assertNull(registry.take(first))
        registry.register(other, target.copy(generation = 4)); assertFalse(registry.cancel(first)); assertTrue(registry.cancel(other))
    }
    @Test fun `a second live request cannot silently replace the first`() {
        val registry = ProjectionRequestRegistry<Any>(); val target = LinkStartRequest(LinkChoice.HOME, 1)
        val first = Any(); registry.register(first, target)
        assertNotNull(runCatching { registry.register(Any(), target) }.exceptionOrNull())
        assertEquals(target, registry.take(first))
    }
}
