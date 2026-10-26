package com.modi.connect.core.plugins

import org.junit.Assert.*
import org.junit.Test

class PluginManifestTest {
    @Test fun `service export version is static and separate from business capabilities`() {
        val id = CapabilityId.parse("community.echo")
        fun declaration(version: String) = PluginManifest(PluginId.parse("community.echo"), "community.author", "0.1.0", "*",
            roles = listOf(PluginRole.Business), providedCapabilities = listOf(id),
            providedServices = listOf(ProvidedService(id, version)))
        assertTrue(PluginManifestValidator.checkShape(declaration("0.1.0")).isEmpty())
        assertTrue(PluginManifestValidator.checkShape(declaration("")).contains(ManifestIssue.MissingVersionRequirement))
    }
    private fun manifest(
        deployment: PluginDeployment = PluginDeployment.SingleEnd,
        roles: List<PluginRole> = listOf(PluginRole.Business),
        packages: List<PackageDependency?> = emptyList(),
        remote: List<RemoteCapabilityRequirement?> = emptyList(),
        permissions: List<String> = emptyList(),
    ) = PluginManifest(
        id = PluginId.parse("community.echo"), publisher = "community.author",
        version = "0.1.0", apiRange = ">=0.1.0 <0.2.0", roles = roles,
        deployment = deployment, packageDependencies = packages,
        remoteRequirements = remote, requestedPermissions = permissions,
    )

    @Test fun `local declaration needs no remote install`() {
        assertTrue(PluginManifestValidator.checkShape(manifest()).isEmpty())
    }

    @Test fun `single end may consume existing remote capability but not install companion`() {
        val capability = CapabilityId.parse("community.echo")
        assertTrue(PluginManifestValidator.checkShape(manifest(
            remote = listOf(RemoteCapabilityRequirement(capability, "^1.0.0")),
        )).isEmpty())
        assertTrue(PluginManifestValidator.checkShape(manifest(remote = listOf(
            RemoteCapabilityRequirement(capability, "^1.0.0", PluginId.parse("community.companion")),
        ))).contains(ManifestIssue.UnexpectedRemoteInstall))
    }

    @Test fun `coordinated declaration describes remote capability`() {
        assertTrue(PluginManifestValidator.checkShape(manifest(PluginDeployment.Coordinated))
            .contains(ManifestIssue.MissingRemoteRequirement))
        assertTrue(PluginManifestValidator.checkShape(manifest(PluginDeployment.Coordinated,
            remote = listOf(RemoteCapabilityRequirement(CapabilityId.parse("community.echo"), "*")),
        )).isEmpty())
    }

    @Test fun `caller collections cannot mutate manifest`() {
        val roles = mutableListOf(PluginRole.Business)
        val dependencies = mutableListOf<PackageDependency?>()
        val declaration = manifest(roles = roles, packages = dependencies)
        roles.clear()
        dependencies.add(PackageDependency(PluginId.parse("unrelated.package"), "*"))
        assertEquals(listOf(PluginRole.Business), declaration.roles)
        assertTrue(declaration.packageDependencies.isEmpty())
        assertThrows(UnsupportedOperationException::class.java) {
            (declaration.roles as MutableList).clear()
        }
    }

    @Test fun `null nested declaration is diagnosed`() {
        assertTrue(PluginManifestValidator.checkShape(manifest(packages = listOf(null)))
            .contains(ManifestIssue.InvalidDeclaration))
    }

    @Test fun `self dependency invalid permission and duplicate role are diagnosed`() {
        val issues = PluginManifestValidator.checkShape(manifest(
            roles = listOf(PluginRole.Business, PluginRole.Business),
            packages = listOf(PackageDependency(PluginId.parse("community.echo"), "")),
            permissions = listOf("../host-secrets"),
        ))
        assertTrue(issues.containsAll(listOf(ManifestIssue.SelfDependency,
            ManifestIssue.InvalidPermission, ManifestIssue.DuplicateDeclaration,
            ManifestIssue.MissingVersionRequirement)))
    }
}
