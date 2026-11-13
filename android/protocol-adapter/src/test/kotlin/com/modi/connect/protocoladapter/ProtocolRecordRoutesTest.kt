package com.modi.connect.protocoladapter

import org.junit.Assert.*
import org.junit.Test

class ProtocolRecordRoutesTest {
    @Test fun staleRouteCannotRemoveReplacementOrAffectAnotherSession() {
        val routes = ProtocolRecordRoutes<Any>(2)
        val oldOwner = Any()
        val newOwner = Any()
        val other = Any()
        val first = ByteArray(16).also { it[0] = 1 }
        val second = ByteArray(16).also { it[0] = 2 }
        val unrelated = ByteArray(16).also { it[0] = 3 }
        val stale = routes.register(first, oldOwner)
        val survivor = routes.register(second, other)
        assertThrows(IllegalStateException::class.java) { routes.register(first, newOwner) }
        assertThrows(IllegalStateException::class.java) { routes.register(unrelated, newOwner) }
        assertTrue(routes.remove(stale))
        val current = routes.register(first, newOwner)
        assertFalse(routes.remove(stale))
        assertSame(newOwner, routes.find(first))
        assertSame(other, routes.find(second))
        assertNull(routes.find(unrelated))
        assertTrue(routes.remove(current))
        assertTrue(routes.remove(survivor))
    }
}
