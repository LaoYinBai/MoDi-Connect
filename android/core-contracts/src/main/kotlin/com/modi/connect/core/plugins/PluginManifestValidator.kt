package com.modi.connect.core.plugins

enum class ManifestIssue {
    UnsupportedSchema, InvalidIdentity, InvalidPublisher, MissingRole, UnknownRole,
    MissingVersionRequirement, InvalidCapability, InvalidPermission, SelfDependency,
    DuplicateDeclaration, MissingRemoteRequirement, UnexpectedRemoteInstall, InvalidDeployment, InvalidDeclaration,
}

/** Structural validation only. Compatibility, provenance and admission remain separate. */
object PluginManifestValidator {
    fun checkShape(manifest: PluginManifest): Set<ManifestIssue> {
        val issues = sortedSetOf<ManifestIssue>()
        if (manifest.schemaVersion != 1) issues.add(ManifestIssue.UnsupportedSchema)
        if (PluginId.tryParse(manifest.id.value) == null) issues.add(ManifestIssue.InvalidIdentity)
        if (!CanonicalPluginIdentifier.isValid(manifest.publisher)) issues.add(ManifestIssue.InvalidPublisher)
        if (!declared(manifest.version, 128) || !declared(manifest.apiRange))
            issues.add(ManifestIssue.MissingVersionRequirement)
        if (manifest.roles.isEmpty()) issues.add(ManifestIssue.MissingRole)
        if (manifest.providedServices.any { it == null } || manifest.packageDependencies.any { it == null } || manifest.serviceDependencies.any { it == null } ||
            manifest.remoteRequirements.any { it == null }) {
            issues.add(ManifestIssue.InvalidDeclaration)
            return java.util.Collections.unmodifiableSet(issues)
        }
        val packages = manifest.packageDependencies.filterNotNull()
        val services = manifest.serviceDependencies.filterNotNull()
        val remote = manifest.remoteRequirements.filterNotNull()
        val exports = manifest.providedServices.filterNotNull()
        if (manifest.roles.distinct().size != manifest.roles.size ||
            manifest.providedCapabilities.distinct().size != manifest.providedCapabilities.size ||
            exports.distinctBy { it.capabilityId }.size != exports.size ||
            packages.distinctBy { it.pluginId }.size != packages.size ||
            services.distinctBy { it.capabilityId }.size != services.size ||
            remote.distinctBy { it.capabilityId }.size != remote.size ||
            manifest.requestedPermissions.distinct().size != manifest.requestedPermissions.size)
            issues.add(ManifestIssue.DuplicateDeclaration)
        manifest.providedCapabilities.forEach {
            if (CapabilityId.tryParse(it.value) == null) issues.add(ManifestIssue.InvalidCapability)
        }
        exports.forEach {
            if (CapabilityId.tryParse(it.capabilityId.value) == null) issues.add(ManifestIssue.InvalidCapability)
            if (!declared(it.contractVersion, 128)) issues.add(ManifestIssue.MissingVersionRequirement)
        }
        manifest.requestedPermissions.forEach {
            if (!CanonicalPluginIdentifier.isValid(it)) issues.add(ManifestIssue.InvalidPermission)
        }
        packages.forEach {
            if (PluginId.tryParse(it.pluginId.value) == null) issues.add(ManifestIssue.InvalidIdentity)
            if (it.pluginId == manifest.id) issues.add(ManifestIssue.SelfDependency)
            if (!declared(it.versionRange)) issues.add(ManifestIssue.MissingVersionRequirement)
        }
        services.forEach {
            if (CapabilityId.tryParse(it.capabilityId.value) == null) issues.add(ManifestIssue.InvalidCapability)
            if (!declared(it.contractRange)) issues.add(ManifestIssue.MissingVersionRequirement)
        }
        remote.forEach {
            if (CapabilityId.tryParse(it.capabilityId.value) == null) issues.add(ManifestIssue.InvalidCapability)
            if (!declared(it.contractRange)) issues.add(ManifestIssue.MissingVersionRequirement)
            if (it.companionPlugin != null && PluginId.tryParse(it.companionPlugin.value) == null)
                issues.add(ManifestIssue.InvalidIdentity)
        }
        if (manifest.deployment == PluginDeployment.Coordinated && remote.isEmpty())
            issues.add(ManifestIssue.MissingRemoteRequirement)
        if (manifest.deployment == PluginDeployment.SingleEnd && remote.any { it.companionPlugin != null })
            issues.add(ManifestIssue.UnexpectedRemoteInstall)
        return java.util.Collections.unmodifiableSet(issues)
    }

    private fun declared(value: String, maximum: Int = 256): Boolean =
        value.isNotEmpty() && value.length <= maximum && value == value.trim() && value.none { it.isISOControl() }
}
