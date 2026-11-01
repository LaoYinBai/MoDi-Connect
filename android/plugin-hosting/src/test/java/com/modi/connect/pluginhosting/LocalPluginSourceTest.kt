package com.modi.connect.pluginhosting

import org.junit.Assert.*
import org.junit.Test

class LocalPluginSourceTest {
    @Test fun `local import is an origin label not a path or repository assertion`() {
        val source = PluginSource.parse("local:import")
        assertEquals(PluginSourceKind.LocalFile, source.kind)
        assertEquals("local:import", source.identity)
        assertTrue(runCatching { PluginSource.parse("local:import/../../payload") }.isFailure)
    }
}
