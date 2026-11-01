package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import org.junit.Assert.*
import org.junit.Test

class PluginCompanionTest {
    private val capability = CapabilityId.parse("community.example")
    private val companion = PluginId.parse("community.companion")
    private fun manifest(deployment: PluginDeployment) = PluginManifest(PluginId.parse("community.local"), "test", "1.0.0", "*",
        deployment = deployment, roles = listOf(PluginRole.Business),
        remoteRequirements = listOf(RemoteCapabilityRequirement(capability, "^1.0.0", companion)))
    @Test fun `single end never requests installation and does not pretend missing capability is ready`() {
        val plan = PluginCompanionPlanner.plan(manifest(PluginDeployment.SingleEnd), emptyList())
        assertTrue(plan.installCandidates.isEmpty()); assertEquals(1, plan.missingCapabilities.size); assertFalse(plan.isReady)
    }
    @Test fun `negotiated compatible capability can be provided by any approved implementation`() {
        val ready = PluginCompanionPlanner.plan(manifest(PluginDeployment.Coordinated), listOf(ProvidedService(capability, "1.4.0")))
        assertTrue(ready.isReady); assertTrue(ready.installCandidates.isEmpty())
        val missing = PluginCompanionPlanner.plan(manifest(PluginDeployment.Coordinated), listOf(ProvidedService(capability, "2.0.0")))
        assertEquals(companion, missing.installCandidates.single())
    }
}
