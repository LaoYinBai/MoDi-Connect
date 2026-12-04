package com.modi.connect.state

import com.modi.connect.core.plugins.*
import com.modi.connect.core.trust.ITrustDomainDirectory
import com.modi.connect.core.trust.ITrustUpdates

/** Protected builtin CoreService (core.trust). Protection comes from host composition, never a manifest role claim.
 * Publishes read-only trust.directory and generation-scoped trust.updates without exposing mutable state or IHostControl commands. */
class TrustCorePlugin(private val service: TrustDomainService) : IPlugin, IServicePlugin {
    companion object {
        val declaration = PluginManifest(
            id = PluginId.parse("core.trust"),
            publisher = "modi.core",
            version = "0.1.0",
            apiRange = "^0.1.28",
            roles = listOf(PluginRole.CoreService),
            providedServices = listOf(
                ProvidedService(CapabilityId.parse("trust.directory"), "0.1.0"),
                ProvidedService(CapabilityId.parse("trust.updates"), "0.1.0"),
            ),
        )
    }

    override suspend fun initialize(context: IPluginContext) {
        context.resources.defer { service.close() }
    }

    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("trust.directory"), ITrustDomainDirectory::class.java) {
            service.createDirectoryView()
        }
        publisher.publish(CapabilityId.parse("trust.updates"), ITrustUpdates::class.java) { context ->
            val binding = context as? IServiceBindingContext ?: throw ServiceAccessException(PluginFailureCode.Incompatible)
            service.createUpdatesView(binding.resources)
        }
    }

    override suspend fun release() {
        service.close()
    }
}
