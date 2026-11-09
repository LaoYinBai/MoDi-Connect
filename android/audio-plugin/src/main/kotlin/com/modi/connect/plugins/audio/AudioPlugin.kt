package com.modi.connect.plugins.audio

import com.modi.connect.audio.pipeline.OpusEncodingConfig
import com.modi.connect.core.plugins.*

/** Built-in business root. Protection comes from the product composition, not this claim.
 * PCM sending is implemented here; receiving/native adapters and approved protocol admission
 * are separate migration slices. Loading this root never opens a device or starts a link.
 */
class AudioPlugin(private val clock: () -> Long = System::nanoTime) : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability, IAudioSendHostStatus {
    private val config = OpusEncodingConfig()
    private val gate = Any()
    private val instances = mutableSetOf<AudioSendingInstance>()
    private var initialized = false
    private var releasing = false
    companion object {
        val channelFactory = CapabilityId.parse("channel.factory")
        val sendCapability = CapabilityId.parse("business.audio.send")
        val pcmSource = CapabilityId.parse("audio.capture.pcm")
        val declaration get() = PluginManifest(PluginId.parse("builtin.business.audio"), "modi.core", "0.1.0", "^0.1.21",
            deployment = PluginDeployment.Coordinated, roles = listOf(PluginRole.Business),
            providedCapabilities = listOf(sendCapability), providedServices = listOf(ProvidedService(sendCapability, "0.1.0")),
            serviceDependencies = listOf(ServiceDependency(channelFactory, "^0.1.0"), ServiceDependency(pcmSource, "^0.1.0")),
            remoteRequirements = listOf(RemoteCapabilityRequirement(CapabilityId.parse("business.audio.receive"), "^0.1.0")))
    }
    override fun getMetrics(request: BusinessInstanceRequest): AudioSendMetrics? = synchronized(gate) {
        instances.singleOrNull { it.snapshot.id == request.id && it.snapshot.generation == request.generation && it.snapshot.scope == request.scope }?.metrics
    }
    override fun getContract() = ProvidedService(sendCapability, "0.1.0")
    override fun registerServices(publisher: IServicePublisher) { publisher.publish(sendCapability, IBusinessCapability::class.java) { this } }
    override suspend fun initialize(context: IPluginContext) {
        synchronized(gate) {
            check(!initialized && !releasing) { "Audio root cannot be reinitialized" }
            context.resources.defer { release() }
            initialized = true
        }
    }
    override fun createInstance(context: IBusinessContext): IBusinessInstance = synchronized(gate) {
        check(initialized && !releasing) { "Audio root is unavailable" }
        require(context.request.scope is BusinessScope.PeerScope) { "Audio sending requires an explicit peer scope" }
        AudioSendingInstance(context, config, clock) { instance -> synchronized(gate) { instances.remove(instance) } }.also {
            context.resources.defer { it.stop() }
            instances.add(it)
        }
    }
    override suspend fun release() {
        val children = synchronized(gate) { releasing = true; instances.toList() }
        val failures = children.mapNotNull { runCatching { it.stop() }.exceptionOrNull() }
        if (failures.isNotEmpty()) throw failures.first().apply { failures.drop(1).forEach(::addSuppressed) }
        synchronized(gate) { initialized = false }
    }
}
