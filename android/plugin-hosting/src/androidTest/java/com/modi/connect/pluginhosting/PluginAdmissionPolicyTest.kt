package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import com.modi.connect.core.plugins.*
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PluginAdmissionPolicyTest {
    private fun manifest(id: String, api: String = "*", permissions: List<String> = emptyList(),
        packages: List<PackageDependency> = emptyList(), services: List<ServiceDependency> = emptyList(),
        exports: List<ProvidedService> = emptyList()) = PluginManifest(PluginId.parse(id), "test.publisher", "0.1.0", api,
        roles = listOf(PluginRole.Business), requestedPermissions = permissions, packageDependencies = packages,
        serviceDependencies = services, providedServices = exports)
    @Test fun exactApiAndDeclaredOnlyPermissionNeedNoExtraAuthorization() {
        assertTrue(PluginAdmissionPolicy("0.1.0", emptyList(), emptySet(), setOf("clipboard.history"), emptySet())
            .check(manifest("community.test", "0.1.0", listOf("clipboard.history"))).isEmpty())
    }
    @Test fun incompatibleApiUnknownPermissionAndUnsupportedRangeFailClosed() {
        val policy = PluginAdmissionPolicy("0.1.0", emptyList(), emptySet(), emptySet(), emptySet())
        assertTrue(PluginAdmissionIssue.ApiIncompatible in policy.check(manifest("community.test", "9.0.0")))
        assertTrue(PluginAdmissionIssue.PermissionUnavailable in policy.check(manifest("community.test", permissions = listOf("filesystem.unrestricted"))))
        assertTrue(PluginAdmissionIssue.UnsupportedRange in policy.check(manifest("community.test", ">=0.1.0 <1.0.0")))
    }
    @Test fun protectedIdentityAndServicesCannotBeTakenOver() {
        val capability = CapabilityId.parse("peer.identity")
        val core = manifest("core.identity", exports = listOf(ProvidedService(capability, "0.1.0")))
        val policy = PluginAdmissionPolicy("0.1.0", listOf(core), setOf(core.id), emptySet(), emptySet())
        assertTrue(PluginAdmissionIssue.ProtectedIdentity in policy.check(core))
        assertTrue(PluginAdmissionIssue.ProtectedService in policy.check(manifest("community.claim", exports = listOf(ProvidedService(capability, "0.1.0")))))
    }
    @Test fun requiredProviderMustBeRealButOptionalAbsenceIsAllowed() {
        val capability = CapabilityId.parse("test.counter")
        val core = manifest("core.counter", exports = listOf(ProvidedService(capability, "0.1.0")))
        val policy = PluginAdmissionPolicy("0.1.0", listOf(core), emptySet(), emptySet(), emptySet())
        assertTrue(policy.check(manifest("community.local", services = listOf(ServiceDependency(capability, "*")),
            packages = listOf(PackageDependency(PluginId.parse("missing.optional"), "*", true)))).isEmpty())
        assertTrue(PluginAdmissionIssue.DependencyMissing in policy.check(manifest("community.local",
            packages = listOf(PackageDependency(PluginId.parse("missing.required"), "*")))))
        assertTrue(PluginAdmissionIssue.DependencyIncompatible in policy.check(manifest("community.local", services = listOf(ServiceDependency(capability, "9.0.0")))))
    }
}
