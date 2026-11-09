package com.modi.connect.sessions

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*

/** Native exact-Session binding outside minimal Runtime; ordinary business consumers use only IChannelFactory. */
class BusinessChannelServicesPlugin(private val isCurrent: (PluginInstanceId) -> Boolean,
    private val authorize: (PluginInstanceId, CapabilityId, ProtocolSessionSnapshot) -> Boolean) : IPlugin, IServicePlugin {
    companion object {
        val factoryCapability = CapabilityId.parse("channel.factory")
        val declaration get() = PluginManifest(PluginId.parse("core.channels"), "modi.core", "0.1.0", "^0.1.19",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(factoryCapability, "0.1.0")),
            packageDependencies = listOf(PackageDependency(PluginId.parse("core.sessions"), "*")))
    }
    private val gate = Any(); private val bindings = mutableMapOf<BusinessInstanceId, Binding>(); private var active = false
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive(); context.resources.defer { release() }; synchronized(gate) { active = true }
    }
    /** Native reservation before Start. Does not grant a Channel or own the Session lifetime. */
    fun bind(owner: PluginInstanceId, request: BusinessInstanceRequest, session: ProtocolSessionOwner): AutoCloseable {
        val snapshot = session.getSnapshot()
        if (!isCurrent(owner) || request.id.value == java.util.UUID(0, 0) || request.generation.value <= 0 ||
            (request.scope as? BusinessScope.PeerScope)?.peerId != snapshot.binding.expectedPeer || snapshot.phase != ProtocolSessionPhase.Authenticated)
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val binding: Binding
        synchronized(gate) {
            if (!active || bindings.size >= 128 || request.id in bindings) throw ServiceAccessException(PluginFailureCode.Unavailable)
            binding = Binding(owner, request, session, session.reserveBusinessBinding()); bindings[request.id] = binding
        }
        return AutoCloseable { synchronized(gate) { if (bindings[request.id] === binding) bindings.remove(request.id) }; binding.reservation.close(); Unit }
    }
    private fun require(context: IServiceBindingContext, purpose: CapabilityId): Binding {
        val binding = synchronized(gate) {
            val request = context.business ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
            val found = bindings[request.id]
            if (!active || found?.owner != context.instanceId || found.request != request) throw ServiceAccessException(PluginFailureCode.Unauthorized)
            found
        }
        val snapshot = binding.session.getSnapshot()
        if (!isCurrent(context.instanceId) || snapshot.phase != ProtocolSessionPhase.Authenticated || !authorize(context.instanceId, purpose, snapshot))
            throw ServiceAccessException(PluginFailureCode.Incompatible)
        synchronized(gate) { if (!active || bindings[binding.request.id] !== binding) throw ServiceAccessException(PluginFailureCode.Unauthorized) }
        return binding
    }
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publishAsyncFactory(factoryCapability, IChannelFactory::class.java) { context ->
            if (context.business == null) throw ServiceAccessException(PluginFailureCode.Unauthorized)
            Factory(context)
        }
    }
    override suspend fun release() { val current = synchronized(gate) { active = false; bindings.values.toList().also { bindings.clear() } }; current.forEach { it.reservation.close() } }
    private data class Binding(val owner: PluginInstanceId, val request: BusinessInstanceRequest, val session: ProtocolSessionOwner, val reservation: AutoCloseable)
    private inner class Factory(private val context: IServiceBindingContext) : IChannelFactory {
        override suspend fun open(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelLease {
            val binding = require(context, purpose)
            val lease = binding.session.openChannel(binding.owner, binding.request, channel, purpose, direction, context.resources)
            try {
                val check = { if (require(context, purpose) !== binding) throw ServiceAccessException(PluginFailureCode.Unauthorized) }
                currentCoroutineContext().ensureActive(); check()
                return if (lease is IChannelMessageLease) MessageLease(lease, check) else Lease(lease, check)
            }
            catch (error: Throwable) { withContext(NonCancellable) { lease.release() }; throw error }
        }
        override suspend fun openMessages(channel: ChannelId, purpose: CapabilityId, direction: ChannelFlowDirection): IChannelMessageLease {
            val lease = open(channel, purpose, direction)
            if (lease is IChannelMessageLease) return lease
            withContext(NonCancellable) { lease.release() }
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_METADATA")
        }
    }
    private open class Lease(private val inner: IChannelLease, private val check: () -> Unit) : IChannelLease {
        override val ownerId get() = run { check(); inner.ownerId }
        override val sessionId get() = run { check(); inner.sessionId }
        override val channelId get() = run { check(); inner.channelId }
        override val generation get() = run { check(); inner.generation }
        override suspend fun send(payload: ByteArray) { check(); inner.send(payload) }
        override fun receive(): Flow<ByteArray> = flow { check(); inner.receive().collect { check(); emit(it) } }
        override suspend fun updateLocalProperties(properties: ChannelProperties) { check(); inner.updateLocalProperties(properties) }
        override fun watchPeerProperties(): Flow<ChannelProperties> = flow { check(); inner.watchPeerProperties().collect { check(); emit(it) } }
        override suspend fun release() { inner.release() }
    }
    private class MessageLease(private val inner: IChannelMessageLease, private val check: () -> Unit) : Lease(inner, check), IChannelMessageLease {
        override fun receiveMessages(): Flow<ChannelMessage> = flow { check(); inner.receiveMessages().collect { check(); emit(it) } }
    }
}
