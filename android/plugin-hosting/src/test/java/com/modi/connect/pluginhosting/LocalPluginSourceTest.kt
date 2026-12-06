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

    @Test fun `reserved role slots fail closed in admission policy`() {
        val admission = PluginAdmissionPolicy("0.1.30", emptyList(), emptySet(), emptySet(), emptySet())
        for (role in listOf(
            com.modi.connect.core.plugins.PluginRole.DataPipeline,
            com.modi.connect.core.plugins.PluginRole.Policy,
            com.modi.connect.core.plugins.PluginRole.ExternalBridge,
        )) {
            val manifest = com.modi.connect.core.plugins.PluginManifest(
                com.modi.connect.core.plugins.PluginId.parse("community.reserved"),
                "community.pub",
                "0.1.0",
                "*",
                roles = listOf(role),
            )
            assertTrue(PluginAdmissionIssue.UnsupportedRole in admission.check(manifest))
        }
    }
}
