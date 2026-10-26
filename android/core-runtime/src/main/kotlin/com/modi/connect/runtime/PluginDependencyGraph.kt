package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.util.Collections

enum class PluginGraphIssue { InvalidManifest, DuplicateIdentity, MissingDependency, AmbiguousCapability, Cycle }
class PluginGraphException(val issue: PluginGraphIssue, val affectedPlugin: PluginId? = null) :
    Exception("Plugin dependency graph rejected: $issue")

/** Pure topology only, never code execution or version/provenance/permission admission. */
object PluginDependencyGraph {
    fun order(selected: Iterable<PluginManifest>): List<PluginId> {
        val manifests = selected.take(129)
        if (manifests.size > 128) throw PluginGraphException(PluginGraphIssue.InvalidManifest)
        val byId = linkedMapOf<PluginId, PluginManifest>()
        manifests.forEach { manifest ->
            if (PluginManifestValidator.checkShape(manifest).isNotEmpty())
                throw PluginGraphException(PluginGraphIssue.InvalidManifest, manifest.id)
            if (byId.put(manifest.id, manifest) != null)
                throw PluginGraphException(PluginGraphIssue.DuplicateIdentity, manifest.id)
        }
        val edges = linkedMapOf<PluginId, Set<PluginId>>()
        manifests.forEach { manifest ->
            val dependencies = mutableSetOf<PluginId>()
            // Shape validation above has already rejected null declarations.
            manifest.packageDependencies.filterNotNull().forEach { dependency ->
                if (byId.containsKey(dependency.pluginId)) dependencies.add(dependency.pluginId)
                else if (!dependency.optional) throw PluginGraphException(PluginGraphIssue.MissingDependency, manifest.id)
            }
            manifest.serviceDependencies.filterNotNull().forEach { dependency ->
                val providers = manifests.filter { provider -> provider.providedServices.filterNotNull()
                    .any { it.capabilityId == dependency.capabilityId } }
                if (providers.size > 1) throw PluginGraphException(PluginGraphIssue.AmbiguousCapability, manifest.id)
                if (providers.size == 1) dependencies.add(providers.single().id)
                else if (!dependency.optional) throw PluginGraphException(PluginGraphIssue.MissingDependency, manifest.id)
            }
            edges[manifest.id] = dependencies
        }
        val visiting = mutableSetOf<PluginId>()
        val visited = mutableSetOf<PluginId>()
        val result = mutableListOf<PluginId>()
        fun visit(id: PluginId) {
            if (id in visited) return
            if (!visiting.add(id)) throw PluginGraphException(PluginGraphIssue.Cycle, id)
            edges.getValue(id).sortedBy { it.value }.forEach(::visit)
            visiting.remove(id)
            visited.add(id)
            result.add(id)
        }
        byId.keys.sortedBy { it.value }.forEach(::visit)
        return Collections.unmodifiableList(result.toList())
    }
}
