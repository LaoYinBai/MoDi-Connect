package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*

enum class PluginAdmissionIssue { InvalidManifest, ApiIncompatible, UnsupportedRange, ProtectedIdentity, ProtectedService,
    PermissionUnavailable, DependencyMissing, DependencyIncompatible, AmbiguousService }

/** Host environment, independent of App Version/Build. Exact/'*' candidate subset fails closed on other ranges.
 * P05 supplies the mature range resolver. No official plugin/source whitelist and no inferred remote consent. */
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
        if (!matches(manifest.apiRange, apiVersion, issues)) issues.add(PluginAdmissionIssue.ApiIncompatible)
        if (manifest.requestedPermissions.any { it !in permissions }) issues.add(PluginAdmissionIssue.PermissionUnavailable)
        val reserved = available.filter { it.id in protectedIds }.flatMap { it.providedServices.filterNotNull() }.map { it.capabilityId }.toSet()
        if (manifest.providedServices.filterNotNull().any { it.capabilityId in reserved }) issues.add(PluginAdmissionIssue.ProtectedService)
        for (dependency in manifest.packageDependencies.filterNotNull()) {
            val provider = available.singleOrNull { it.id == dependency.pluginId }
            if (provider == null) { if (!dependency.optional) issues.add(PluginAdmissionIssue.DependencyMissing) }
            else if (!matches(dependency.versionRange, provider.version, issues)) issues.add(PluginAdmissionIssue.DependencyIncompatible)
        }
        for (dependency in manifest.serviceDependencies.filterNotNull()) {
            val providers = available.flatMap { it.providedServices.filterNotNull() }.filter { it.capabilityId == dependency.capabilityId }
            when {
                providers.isEmpty() -> if (!dependency.optional) issues.add(PluginAdmissionIssue.DependencyMissing)
                providers.size != 1 -> issues.add(PluginAdmissionIssue.AmbiguousService)
                !matches(dependency.contractRange, providers.single().contractVersion, issues) -> issues.add(PluginAdmissionIssue.DependencyIncompatible)
            }
        }
        return java.util.Collections.unmodifiableSet(issues)
    }
    private fun matches(range: String, provided: String, issues: MutableSet<PluginAdmissionIssue>): Boolean {
        rangeMatches?.let { return it(range, provided) }
        if (range == "*") return true
        if (!PluginPackageDeclaration.canonicalVersion(range)) { issues.add(PluginAdmissionIssue.UnsupportedRange); return false }
        return range == provided // Exact identity, never lexical version ordering.
    }
}
