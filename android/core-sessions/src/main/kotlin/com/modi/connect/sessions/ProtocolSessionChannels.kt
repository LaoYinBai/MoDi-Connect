package com.modi.connect.sessions

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.sessions.IConnectionUsageLease
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

internal data class ChannelAuthority(val binding: ProtocolSessionBinding, val lease: IProtocolSessionLease)

/** Native broker of validated business leases, never a wire codec or a physical-close API. */
internal class ProtocolSessionChannels(private val session: SessionRegistry.SessionHandle, private val activeConnection: () -> ConnectionLeasePool.ConnectionOwner,
    private val authority: () -> ChannelAuthority, private val quarantine: (String) -> Unit, private val lifetime: Job, private val gate: Any) {
    val isIdle get() = synchronized(gate) { channels.isEmpty() && pending.isEmpty() }
    private var closing = false
    private val channels = mutableMapOf<Pair<BusinessInstanceId, ChannelId>, BoundChannel>()
    private val pending = mutableMapOf<Pair<BusinessInstanceId, ChannelId>, CompletableDeferred<Unit>>()
    suspend fun open(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
        direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease =
        openCore(owner, request, channel, purpose, direction, allowedProviders = null, resources)
    suspend fun open(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
        direction: ChannelFlowDirection, allowedProviders: List<TransportProviderId>, resources: IResourceScope): IChannelLease =
        openCore(owner, request, channel, purpose, direction, allowedProviders, resources)
    private suspend fun openCore(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
        direction: ChannelFlowDirection, allowedProviders: List<TransportProviderId>?, resources: IResourceScope): IChannelLease {
        val authenticated = authority()
        require(owner.value != UUID(0, 0) && request.id.value != UUID(0, 0) && request.generation.value > 0 &&
            (request.scope as? BusinessScope.PeerScope)?.peerId == authenticated.binding.expectedPeer)
        val key = request.id to channel; val finished = CompletableDeferred<Unit>()
        synchronized(gate) {
            authority(); check(!closing && channels.size + pending.size < 128 && key !in channels && key !in pending) { "Duplicate Channel or budget exceeded" }
            pending[key] = finished
        }
        var use: IConnectionUsageLease? = null; var underlying: IChannelLease? = null; var bound: BoundChannel? = null; var attached = false
        try {
            return owned(lifetime) {
                use = activeConnection().acquire(resources, session, owner, request, purpose)
                session.attachBusiness(owner, request, channel); attached = true // Topology reservation, not business Ready.
                val opened = if (allowedProviders == null) authenticated.lease.openChannel(owner, request, channel, purpose, direction, resources)
                    else authenticated.lease.openChannel(owner, request, channel, purpose, direction, allowedProviders, resources); underlying = opened
                if (opened.ownerId != request.id || opened.generation != request.generation || opened.channelId != channel || opened.sessionId != authenticated.binding.sessionId) {
                    underlying = null // Identity mismatch grants NO authority to release that foreign handle.
                    quarantine("Protocol returned a foreign Channel binding"); error("Protocol returned a foreign business Channel")
                }
                val granted = if (opened is IChannelMessageLease) BoundMessageChannel(owner, request, channel, direction, opened, use!!)
                    else BoundChannel(owner, request, channel, direction, opened, use!!)
                bound = granted; synchronized(gate) { channels[key] = granted }
                authority(); currentCoroutineContext().ensureActive(); resources.defer { granted.release() }; granted
            }
        } catch (opening: Exception) {
            withContext(NonCancellable) {
                try {
                    if (bound != null) bound!!.release()
                    else {
                        underlying?.release(); use?.release()
                        if (attached) session.detachBusiness(owner, request.id, request.generation, channel)
                    }
                } catch (cleanup: Exception) { opening.addSuppressed(cleanup) }
            }
            throw opening
        } finally { synchronized(gate) { pending.remove(key) }; finished.complete(Unit) }
    }
    suspend fun closeAll(): List<Exception> {
        val work = synchronized(gate) { closing = true; pending.values.toList() }
        work.forEach { it.await() }
        val current = synchronized(gate) { channels.values.toList() }; val failures = mutableListOf<Exception>()
        current.forEach { try { it.release() } catch (error: Exception) { failures.add(error) } }
        return failures
    }
    private fun released(channel: BoundChannel) {
        session.detachBusiness(channel.pluginOwner, channel.request.id, channel.request.generation, channel.channelId)
        synchronized(gate) { val key = channel.ownerId to channel.channelId; if (channels[key] === channel) channels.remove(key) }
    }
    private suspend fun <T> owned(owner: Job, body: suspend () -> T): T = coroutineScope {
        val handle = owner.invokeOnCompletion { cancel(CancellationException("Channel owner ended")) }
        try { ensureActive(); body() } finally { handle.dispose() }
    }
    private open inner class BoundChannel(val pluginOwner: PluginInstanceId, val request: BusinessInstanceRequest,
        override val channelId: ChannelId, private val direction: ChannelFlowDirection, protected val underlying: IChannelLease,
        private val use: IConnectionUsageLease) : IChannelLease {
        private val callGate = Any(); private val io = Job(); private val reader = AtomicBoolean(); private val propertyReader = AtomicBoolean()
        private var ending = false; private var calls = 0
        private val drained = CompletableDeferred<Unit>(); private var releaseTask: Deferred<Unit>? = null
        override val ownerId get() = request.id
        override val generation get() = request.generation
        override val sessionId get() = session.getSnapshot().id
        private fun enter() = synchronized(callGate) { check(!ending) { "Channel binding revoked" }; authority(); calls++ }
        private fun exit() { synchronized(callGate) { if (--calls == 0 && ending) drained.complete(Unit) } }
        override suspend fun send(payload: ByteArray) {
            check(direction != ChannelFlowDirection.ReceiveOnly) { "Receive-only Channel" }; enter()
            try { owned(io) { underlying.send(payload) } } finally { exit() }
        }
        protected fun <T> read(source: () -> Flow<T>, properties: Boolean = false): Flow<T> = flow {
            val selectedReader = if (properties) propertyReader else reader
            check(properties || direction != ChannelFlowDirection.SendOnly) { "Send-only Channel" }; enter(); var ownsReader = false
            try {
                check(selectedReader.compareAndSet(false, true)) { "Channel already has a receive consumer" }; ownsReader = true
                owned(io) { source().collect { currentCoroutineContext().ensureActive(); authority(); emit(it) } }
            } finally { if (ownsReader) selectedReader.set(false); exit() }
        }
        override suspend fun updateLocalProperties(properties: ChannelProperties) { enter(); try { owned(io) { underlying.updateLocalProperties(properties) } } finally { exit() } }
        override fun watchPeerProperties() = read(underlying::watchPeerProperties, true)
        override fun receive() = read(underlying::receive)
        override suspend fun release() {
            val task = synchronized(callGate) {
                ending = true; if (calls == 0) drained.complete(Unit)
                releaseTask ?: run {
                    val root = SupervisorJob()
                    CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                        try { io.cancel(); underlying.release(); drained.await(); use.release(); released(this@BoundChannel) }
                        finally { root.complete() }
                    }.also { releaseTask = it }
                }
            }
            task.start(); task.await()
        }
    }
    private inner class BoundMessageChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        direction: ChannelFlowDirection, private val messages: IChannelMessageLease, use: IConnectionUsageLease)
        : BoundChannel(owner, request, channel, direction, messages, use), IChannelMessageLease {
        override fun receiveMessages(): Flow<ChannelMessage> = read(messages::receiveMessages)
    }
}
