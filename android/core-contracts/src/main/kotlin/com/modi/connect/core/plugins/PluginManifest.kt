package com.modi.connect.core.plugins

import java.util.Collections

enum class PluginRole { Business, Transport, CoreService, Ui, DataPipeline, Policy, ExternalBridge }
enum class PluginDeployment { SingleEnd, Coordinated }

data class PackageDependency(val pluginId: PluginId, val versionRange: String, val optional: Boolean = false)
data class ServiceDependency(val capabilityId: CapabilityId, val contractRange: String, val optional: Boolean = false)
data class ProvidedService(val capabilityId: CapabilityId, val contractVersion: String)
data class RemoteCapabilityRequirement(
    val capabilityId: CapabilityId, val contractRange: String, val companionPlugin: PluginId? = null,
)

/** Static claims, never execution authority. Lists are immutable snapshots of caller data. */
class PluginManifest(
    val id: PluginId,
    val publisher: String,
    val version: String,
    val apiRange: String,
    val schemaVersion: Int = 1,
    val deployment: PluginDeployment = PluginDeployment.SingleEnd,
    roles: List<PluginRole> = emptyList(),
    providedCapabilities: List<CapabilityId> = emptyList(),
    providedServices: List<ProvidedService?> = emptyList(),
    packageDependencies: List<PackageDependency?> = emptyList(),
    serviceDependencies: List<ServiceDependency?> = emptyList(),
    remoteRequirements: List<RemoteCapabilityRequirement?> = emptyList(),
    requestedPermissions: List<String> = emptyList(),
) {
    val roles: List<PluginRole> = freeze(roles)
    val providedCapabilities: List<CapabilityId> = freeze(providedCapabilities)
    val providedServices: List<ProvidedService?> = freeze(providedServices)
    val packageDependencies: List<PackageDependency?> = freeze(packageDependencies)
    val serviceDependencies: List<ServiceDependency?> = freeze(serviceDependencies)
    val remoteRequirements: List<RemoteCapabilityRequirement?> = freeze(remoteRequirements)
    val requestedPermissions: List<String> = freeze(requestedPermissions)

    private fun <T> freeze(values: List<T>): List<T> = Collections.unmodifiableList(ArrayList(values))
}
