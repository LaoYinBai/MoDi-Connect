package com.modi.connect.runtime

import com.modi.connect.core.plugins.*

enum class PluginVersionIssue { ApiIncompatible, UnsupportedRange, DependencyMissing, DependencyIncompatible, AmbiguousService }

/** Pure compatibility of selected manifests, never source/permission admission or automatic dependency selection. */
object PluginVersionCompatibility {
    fun check(manifest: PluginManifest, available: List<PluginManifest>, apiVersion: String,
        matches: ((String, String) -> Boolean)? = null): Set<PluginVersionIssue> {
        val issues = linkedSetOf<PluginVersionIssue>()
        fun match(range: String, provided: String): Boolean {
            matches?.let { return it(range, provided) }
            if (!PluginVersionRange.isValidRange(range)) { issues.add(PluginVersionIssue.UnsupportedRange); return false }
            return PluginVersionRange.matches(range, provided)
        }
        if (!match(manifest.apiRange, apiVersion)) issues.add(PluginVersionIssue.ApiIncompatible)
        for (dependency in manifest.packageDependencies.filterNotNull()) {
            val provider = available.singleOrNull { it.id == dependency.pluginId }
            if (provider == null) { if (!dependency.optional) issues.add(PluginVersionIssue.DependencyMissing) }
            else if (!match(dependency.versionRange, provider.version)) issues.add(PluginVersionIssue.DependencyIncompatible)
        }
        for (dependency in manifest.serviceDependencies.filterNotNull()) {
            val providers = available.flatMap { it.providedServices.filterNotNull() }.filter { it.capabilityId == dependency.capabilityId }
            when {
                providers.isEmpty() -> if (!dependency.optional) issues.add(PluginVersionIssue.DependencyMissing)
                providers.size != 1 -> issues.add(PluginVersionIssue.AmbiguousService)
                !match(dependency.contractRange, providers.single().contractVersion) -> issues.add(PluginVersionIssue.DependencyIncompatible)
            }
        }
        return java.util.Collections.unmodifiableSet(issues)
    }
}
