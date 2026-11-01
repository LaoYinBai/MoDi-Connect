package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.util.Collections

/** Capability planning only. Suggestions are not installation requests or user consent. */
object PluginCompanionPlanner {
    class PlanResult(missing: List<RemoteCapabilityRequirement>, candidates: List<PluginId>) {
        val missingCapabilities: List<RemoteCapabilityRequirement> = Collections.unmodifiableList(ArrayList(missing))
        val installCandidates: List<PluginId> = Collections.unmodifiableList(ArrayList(candidates))
        val isReady get() = missingCapabilities.isEmpty()
    }
    fun plan(manifest: PluginManifest, capabilities: List<ProvidedService>): PlanResult {
        val missing = manifest.remoteRequirements.map { requireNotNull(it) }.filter { requirement ->
            capabilities.none { it.capabilityId == requirement.capabilityId && PluginVersionRange.matches(requirement.contractRange, it.contractVersion) }
        }
        val candidates = if (manifest.deployment == PluginDeployment.Coordinated) missing.mapNotNull { it.companionPlugin }.distinct() else emptyList()
        return PlanResult(missing, candidates)
    }
}
