package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import org.junit.Assert.*
import org.junit.Test

class PluginDependencyGraphTest {
    private val capability = CapabilityId.parse("peer.identity")
    private fun manifest(id: String, packages: List<PackageDependency> = emptyList(),
        services: List<ServiceDependency> = emptyList(), exports: List<ProvidedService> = emptyList(),
        features: List<CapabilityId> = emptyList(), schema: Int = 1) = PluginManifest(
        PluginId.parse(id), "test.publisher", "0.1.0", "*", schemaVersion = schema,
        roles = listOf(PluginRole.Business), packageDependencies = packages,
        serviceDependencies = services, providedServices = exports, providedCapabilities = features)

    @Test fun `package and service edges order provider before consumer`() {
        val provider = manifest("core.identity", exports = listOf(ProvidedService(capability, "0.1.0")))
        val consumer = manifest("community.audio", packages = listOf(PackageDependency(provider.id, "*")),
            services = listOf(ServiceDependency(capability, "*")))
        assertEquals(listOf(provider.id, consumer.id), PluginDependencyGraph.order(listOf(consumer, provider)))
    }

    @Test fun `missing required dependency is diagnostic before code execution`() {
        val consumer = manifest("community.audio", packages = listOf(PackageDependency(PluginId.parse("missing.provider"), "*")))
        val failure = assertThrows(PluginGraphException::class.java) { PluginDependencyGraph.order(listOf(consumer)) }
        assertEquals(PluginGraphIssue.MissingDependency, failure.issue)
        assertEquals(consumer.id, failure.affectedPlugin)
    }

    @Test fun `missing optional dependency stays absent`() {
        val consumer = manifest("community.audio", packages = listOf(PackageDependency(PluginId.parse("missing.optional"), "*", true)))
        assertEquals(listOf(consumer.id), PluginDependencyGraph.order(listOf(consumer)))
    }

    @Test fun `selected dependency cycle is rejected`() {
        val first = manifest("community.first", packages = listOf(PackageDependency(PluginId.parse("community.second"), "*")))
        val second = manifest("community.second", packages = listOf(PackageDependency(first.id, "*")))
        assertEquals(PluginGraphIssue.Cycle, assertThrows(PluginGraphException::class.java) {
            PluginDependencyGraph.order(listOf(first, second))
        }.issue)
    }

    @Test fun `ambiguous capability never uses registration order`() {
        val first = manifest("community.first", exports = listOf(ProvidedService(capability, "0.1.0")))
        val second = manifest("community.second", exports = listOf(ProvidedService(capability, "0.1.0")))
        val consumer = manifest("community.consumer", services = listOf(ServiceDependency(capability, "*")))
        assertEquals(PluginGraphIssue.AmbiguousCapability, assertThrows(PluginGraphException::class.java) {
            PluginDependencyGraph.order(listOf(consumer, first, second))
        }.issue)
    }

    @Test fun `duplicate identity and invalid shape cannot enter graph`() {
        val plugin = manifest("community.local")
        assertEquals(PluginGraphIssue.DuplicateIdentity, assertThrows(PluginGraphException::class.java) {
            PluginDependencyGraph.order(listOf(plugin, plugin))
        }.issue)
        assertEquals(PluginGraphIssue.InvalidManifest, assertThrows(PluginGraphException::class.java) {
            PluginDependencyGraph.order(listOf(manifest("community.invalid", schema = 99)))
        }.issue)
    }

    @Test fun `independent roots have deterministic order`() {
        val first = manifest("community.a")
        val second = manifest("community.z")
        assertEquals(PluginDependencyGraph.order(listOf(first, second)), PluginDependencyGraph.order(listOf(second, first)))
    }

    @Test fun `business capability claim cannot satisfy service dependency`() {
        val feature = manifest("community.feature", features = listOf(capability))
        val consumer = manifest("community.consumer", services = listOf(ServiceDependency(capability, "*")))
        assertEquals(PluginGraphIssue.MissingDependency, assertThrows(PluginGraphException::class.java) {
            PluginDependencyGraph.order(listOf(feature, consumer))
        }.issue)
    }
}
