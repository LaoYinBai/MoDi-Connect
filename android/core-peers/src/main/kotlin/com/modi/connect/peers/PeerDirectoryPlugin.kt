package com.modi.connect.peers

import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*

/** Builtin core service. Protection comes from trusted host composition, never the role string. */
class PeerDirectoryPlugin(private val directory: PeerDirectory) : IPlugin, IServicePlugin {
    private var expiry: IOwnedWork? = null
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.peers"), "modi.core", "0.1.0", "^0.1.3",
            roles = listOf(PluginRole.CoreService), providedServices = listOf("peer.directory", "peer.updates", "peer.targets")
                .map { ProvidedService(CapabilityId.parse(it), "0.1.0") })
    }
    override suspend fun initialize(context: IPluginContext) {
        context.resources.defer { directory.close() }
        expiry = context.resources.launch { while (currentCoroutineContext().isActive) { delay(1000); directory.expireObservations() } }
    }
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("peer.directory"), IPeerDirectory::class.java) { directory.createView(it.instanceId) }
        publisher.publish(CapabilityId.parse("peer.updates"), IPeerUpdates::class.java) {
            directory.createUpdatesView(it.instanceId, (it as? IServiceBindingContext ?: throw ServiceAccessException(PluginFailureCode.Incompatible)).resources)
        }
        publisher.publish(CapabilityId.parse("peer.targets"), IPeerTargetCommands::class.java) {
            directory.createCommandsView(it.instanceId, (it as? IServiceBindingContext ?: throw ServiceAccessException(PluginFailureCode.Incompatible)).resources)
        }
    }
    override suspend fun release() {
        expiry?.let { work ->
            work.requestCancel()
            try { work.awaitCompletion() } catch (_: CancellationException) { currentCoroutineContext().ensureActive() }
        }
        directory.close()
    }
}
