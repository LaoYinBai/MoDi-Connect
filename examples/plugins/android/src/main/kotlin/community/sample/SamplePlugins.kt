package community.sample

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

class LocalPlugin : IPlugin, IBusinessPlugin {
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit
    override fun createInstance(context: IBusinessContext): IBusinessInstance {
        require(context.request.scope == BusinessScope.Local) { "Local scope required" }
        return LocalInstance(context)
    }
    private class LocalInstance(private val context: IBusinessContext) : IBusinessInstance {
        private var work: IOwnedWork? = null
        override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope,
            context.request.generation, BusinessInstanceState.Created)
            private set
        override suspend fun start() {
            check(work == null) { "Prior work must finish before Start" }
            work = context.resources.launch { awaitCancellation() }
            snapshot = snapshot.copy(state = BusinessInstanceState.Running)
        }
        override suspend fun stop() {
            work?.let {
                it.requestCancel()
                try { it.awaitCompletion() }
                catch (_: CancellationException) { currentCoroutineContext().ensureActive() }
                work = null
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
        }
    }
}

class ProviderPlugin : IPlugin, IServicePlugin {
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("sample.events"), Runnable::class.java) { Runnable { } }
    }
}

class PeerPlugin : IPlugin, IBusinessPlugin, IServicePlugin, IBusinessCapability {
    private val peerCapability = CapabilityId.parse("sample.peer")
    private val factoryCapability = CapabilityId.parse("channel.factory")
    private val primaryChannel = com.modi.connect.core.connectivity.ChannelId.parse("sample/primary")
    private val greetingPayload = "modi.sample.peer:v1".encodeToByteArray()

    @Volatile var receivedMessages: Int = 0
        private set
    @Volatile var verifiedPeerState: String? = null
        private set

    override fun getContract(): ProvidedService = ProvidedService(peerCapability, "0.1.0")
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(peerCapability, IBusinessCapability::class.java) { this }
    }
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit

    override fun createInstance(context: IBusinessContext): IBusinessInstance {
        require(context.request.scope is BusinessScope.PeerScope) { "Confirmed peer scope required" }
        return PeerInstance(this, context)
    }

    private fun recordVerifiedMessage() {
        synchronized(this) {
            receivedMessages += 1
            verifiedPeerState = "verified"
        }
    }

    private fun recordPeerState(state: String) {
        synchronized(this) {
            if (state == "verified" || verifiedPeerState == null) verifiedPeerState = state
        }
    }

    private class PeerInstance(
        private val parent: PeerPlugin,
        private val context: IBusinessContext,
    ) : IBusinessInstance {
        private var factory: IServiceLease<com.modi.connect.core.channels.IChannelFactory>? = null
        private var channel: com.modi.connect.core.channels.IChannelMessageLease? = null
        private var receiving: IOwnedWork? = null
        private var properties: IOwnedWork? = null

        override var snapshot = BusinessInstanceSnapshot(
            context.request.id, context.request.scope, context.request.generation, BusinessInstanceState.Created)
            private set

        override suspend fun start() {
            currentCoroutineContext().ensureActive()
            check(channel == null && factory == null) { "Prior peer channel must stop first" }
            val acquiredFactory = context.services.acquire(
                parent.factoryCapability, com.modi.connect.core.channels.IChannelFactory::class.java)
            var openedChannel: com.modi.connect.core.channels.IChannelMessageLease? = null
            try {
                openedChannel = acquiredFactory.service.openMessages(
                    parent.primaryChannel,
                    parent.peerCapability,
                    com.modi.connect.core.channels.ChannelFlowDirection.Duplex,
                )
                openedChannel.updateLocalProperties(
                    com.modi.connect.core.channels.ChannelProperties(
                        listOf(com.modi.connect.core.channels.ChannelProperty("sample.state", "ready"))))
                openedChannel.send(parent.greetingPayload)

                properties = context.resources.launch {
                    openedChannel.watchPeerProperties().collect { props ->
                        val state = props.values.singleOrNull { it.name == "sample.state" }?.value
                        if (state != null && state.length in 1..64) parent.recordPeerState(state)
                    }
                }
                receiving = context.resources.launch {
                    var acknowledged = false
                    openedChannel.receiveMessages().collect { message ->
                        val seq = message.sequence
                        if (seq == null || (seq.bitWidth != 32 && seq.bitWidth != 64)) {
                            throw UnsupportedOperationException("Sample peer requires approved sequence metadata")
                        }
                        val bytes = message.payload
                        if (bytes.isEmpty() || bytes.size > 4096) {
                            throw IllegalArgumentException("Sample peer payload exceeded bounded frame limit")
                        }
                        if (bytes.contentEquals(parent.greetingPayload)) {
                            parent.recordVerifiedMessage()
                            if (!acknowledged) {
                                acknowledged = true
                                openedChannel.updateLocalProperties(
                                    com.modi.connect.core.channels.ChannelProperties(
                                        listOf(com.modi.connect.core.channels.ChannelProperty("sample.state", "verified"))))
                            }
                        }
                    }
                }
                factory = acquiredFactory
                channel = openedChannel
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            } catch (error: Throwable) {
                kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                    runCatching { openedChannel?.release() }
                    runCatching { acquiredFactory.release() }
                }
                snapshot = snapshot.copy(state = BusinessInstanceState.StartFailed)
                throw error
            }
        }

        override suspend fun stop() {
            receiving?.requestCancel()
            properties?.requestCancel()
            kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                try { channel?.release() } finally { channel = null }
            }
            for (work in listOf(receiving, properties)) {
                if (work == null) continue
                try { work.awaitCompletion() }
                catch (_: CancellationException) { currentCoroutineContext().ensureActive() }
            }
            receiving = null
            properties = null
            kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) {
                try { factory?.release() } finally { factory = null }
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
        }
    }
}
