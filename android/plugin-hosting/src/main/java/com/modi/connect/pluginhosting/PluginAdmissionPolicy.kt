package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.PluginVersionCompatibility

enum class PluginAdmissionIssue { InvalidManifest, ApiIncompatible, UnsupportedRange, ProtectedIdentity, ProtectedService,
    PermissionUnavailable, DependencyMissing, DependencyIncompatible, AmbiguousService, UnsupportedRole }

/** Host environment, independent of App Version/Build. Mature common NPM range contract.
 * No official plugin/source whitelist and no inferred remote consent. */
class PluginAdmissionPolicy(private val apiVersion: String, available: List<PluginManifest>, protectedIds: Set<PluginId>,
    declarationOnlyPermissions: Set<String>, grantedPermissions: Set<String>,
    private val rangeMatches: ((String, String) -> Boolean)? = null) {
    private val available = available.toList()
    private val protectedIds = protectedIds.toSet()
    private val permissions = declarationOnlyPermissions + grantedPermissions
    init {
        require(PluginPackageDeclaration.canonicalVersion(apiVersion) && available.size <= 128 &&
            available.all { PluginManifestValidator.checkShape(it).isEmpty() } && available.distinctBy { it.id }.size == available.size)
    }
    fun check(manifest: PluginManifest): Set<PluginAdmissionIssue> {
        val issues = linkedSetOf<PluginAdmissionIssue>()
        if (PluginManifestValidator.checkShape(manifest).isNotEmpty()) return setOf(PluginAdmissionIssue.InvalidManifest)
        if (manifest.id in protectedIds) issues.add(PluginAdmissionIssue.ProtectedIdentity)
        for (issue in PluginVersionCompatibility.check(manifest, available, apiVersion, rangeMatches))
            issues.add(PluginAdmissionIssue.valueOf(issue.name))
        if (manifest.requestedPermissions.any { it !in permissions }) issues.add(PluginAdmissionIssue.PermissionUnavailable)
        if (manifest.roles.any { it == PluginRole.DataPipeline || it == PluginRole.Policy || it == PluginRole.ExternalBridge })
            issues.add(PluginAdmissionIssue.UnsupportedRole)
        val reserved = available.filter { it.id in protectedIds }.flatMap { it.providedServices.filterNotNull() }.map { it.capabilityId }.toSet()
        if (manifest.providedServices.filterNotNull().any { it.capabilityId in reserved }) issues.add(PluginAdmissionIssue.ProtectedService)
        return java.util.Collections.unmodifiableSet(issues)
    }
}
