package com.modi.connect.sessions

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import java.util.Collections
import java.util.UUID

/** Core-owned two-party topology. Never opens a transport, authenticates a claim or starts business work. */
class SessionRegistry(private val local: PeerId) : ISessionDirectory {
    private val gate = Any()
    private val sessions = linkedMapOf<SessionId, SessionHandle>()
    private var stopping = false
    private val updates = SessionUpdateHub(gate, ::getSnapshot)
    fun createUpdatesView(caller: PluginInstanceId, resources: IResourceScope): ISessionUpdates = updates.createView(caller, resources)
    private fun changed() { if (updates.hasSubscribers) updates.publish(getSnapshot()) }
    companion object {
        internal fun filter(all: SessionDirectorySnapshot, caller: PluginInstanceId) = SessionDirectorySnapshot(
            Collections.unmodifiableList(all.sessions.filter { session -> session.ownerId == caller || session.businesses.any { it.ownerId == caller } }
                .map { session -> if (session.ownerId == caller) session else session.copy(businesses = Collections.unmodifiableList(session.businesses.filter { it.ownerId == caller })) }))
    }
    fun requestStop(): Unit = synchronized(gate) { stopping = true; sessions.values.forEach { it.requestClose() } }
    fun completeStop(): Unit = synchronized(gate) {
        check(stopping && sessions.values.none { it.snapshotCore().connections.isNotEmpty() || it.snapshotCore().businesses.isNotEmpty() }) { "Session resource cleanup has not converged" }
        sessions.values.toList().forEach { it.completeClose() }
        updates.close()
    }
    init { validatePeer(local) }
    fun open(remote: PeerId, owner: PluginInstanceId): SessionHandle = synchronized(gate) {
        validatePeer(remote); require(remote != local && owner.value != UUID(0, 0))
        check(!stopping && sessions.size < 128) { "Stopped registry or active session budget exceeded" }
        val id = SessionId.parse(UUID.randomUUID().toString())
        SessionHandle(this, id, local, remote, owner).also { sessions[id] = it; changed() }
    }
    override fun getSnapshot(): SessionDirectorySnapshot = synchronized(gate) {
        SessionDirectorySnapshot(Collections.unmodifiableList(sessions.values.map { it.snapshotCore() }))
    }
    fun createView(caller: PluginInstanceId): ISessionDirectory = object : ISessionDirectory {
        override fun getSnapshot(): SessionDirectorySnapshot {
            return filter(this@SessionRegistry.getSnapshot(), caller)
        }
    }
    internal fun owns(session: SessionHandle): Boolean = synchronized(gate) { sessions[session.getSnapshot().id] === session }
    private fun validatePeer(peer: PeerId) { require(PeerId.tryParse(peer.value) != null && peer.value.none(Char::isISOControl)) }
    class SessionHandle internal constructor(private val registry: SessionRegistry, private val id: SessionId,
        private val local: PeerId, private val remote: PeerId, private val owner: PluginInstanceId) {
        private var phase = PeerSessionPhase.Created
        private var failure: PluginFailure? = null
        private val connections = linkedMapOf<ConnectionId, ConnectionBinding>()
        private val connectionGenerations = mutableMapOf<ConnectionId, ExecutionGeneration>()
        private val businesses = linkedMapOf<Pair<BusinessInstanceId, ChannelId>, SessionBusinessSnapshot>()
        private val generations = mutableMapOf<BusinessInstanceId, Pair<PluginInstanceId, ExecutionGeneration>>()
        fun getSnapshot(): PeerSessionSnapshot = synchronized(registry.gate) { snapshotCore() }
        internal fun snapshotCore() = PeerSessionSnapshot(id, local, remote, owner, phase,
            Collections.unmodifiableList(connections.values.map { it.snapshot }), Collections.unmodifiableList(businesses.values.toList()), failure)
        fun bindConnection(peer: PeerId, connection: ConnectionId, provider: TransportProviderId): ConnectionBinding = synchronized(registry.gate) {
            ensureAccepting()
            check(peer == remote && connection.value != UUID(0, 0) && TransportProviderId.tryParse(provider.value) != null) { "Invalid connection or third peer" }
            check(connections.size < 32 && connection !in connections && (connectionGenerations.size < 256 || connection in connectionGenerations)) { "Connection already bound or budget exceeded" }
            val generation = connectionGenerations[connection]?.next() ?: ExecutionGeneration.from(1)
            ConnectionBinding(this, SessionConnectionSnapshot(connection, provider, generation)).also {
                connections[connection] = it; connectionGenerations[connection] = generation; phase = PeerSessionPhase.TransportBound; registry.changed()
            }
        }
        fun unbindConnection(binding: ConnectionBinding): Unit = synchronized(registry.gate) {
            check(binding.owner === this) { "Foreign session binding" }
            if (phase == PeerSessionPhase.Closed) return@synchronized
            ensureCurrent()
            val current = connections[binding.snapshot.id] ?: return@synchronized
            check(current === binding) { "Stale binding cannot remove replacement" }
            connections.remove(binding.snapshot.id)
            if (phase == PeerSessionPhase.TransportBound && connections.isEmpty()) phase = PeerSessionPhase.Created
            registry.changed()
        }
        fun attachBusiness(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId): Unit = synchronized(registry.gate) {
            ensureAccepting()
            check(owner.value != UUID(0, 0) && request.id.value != UUID(0, 0) && request.generation.value > 0 &&
                (request.scope as? BusinessScope.PeerScope)?.peerId == remote && ChannelId.tryParse(channel.value) != null) { "Business does not belong to this peer scope" }
            val old = generations[request.id]; val active = businesses.keys.any { it.first == request.id }
            check(old == null || (old.first == owner && request.generation.value >= old.second.value &&
                (request.generation == old.second || !active) && (request.generation != old.second || active))) { "Stale or unreleased business generation" }
            check(businesses.size < 128 && (generations.size < 256 || request.id in generations)) { "Business budget exceeded" }
            val key = request.id to channel; check(key !in businesses) { "Business channel already bound" }
            businesses[key] = SessionBusinessSnapshot(owner, request.id, request.generation, channel); generations[request.id] = owner to request.generation
            registry.changed()
        }
        fun detachBusiness(owner: PluginInstanceId, id: BusinessInstanceId, generation: ExecutionGeneration, channel: ChannelId): Unit = synchronized(registry.gate) {
            ensureCurrent(); val binding = businesses[id to channel] ?: return@synchronized
            check(binding.ownerId == owner && binding.generation == generation) { "Stale release cannot affect replacement" }
            businesses.remove(id to channel); registry.changed()
        }
        fun requestClose(): Unit = synchronized(registry.gate) { if (phase != PeerSessionPhase.Closed) { ensureCurrent(); phase = PeerSessionPhase.Closing; registry.changed() } }
        fun markFailed(reason: PluginFailure): Unit = synchronized(registry.gate) { ensureCurrent(); failure = reason; phase = PeerSessionPhase.Failed; registry.changed() }
        fun completeClose(): Unit = synchronized(registry.gate) {
            if (phase == PeerSessionPhase.Closed) return@synchronized
            ensureCurrent(); check(phase == PeerSessionPhase.Closing && connections.isEmpty() && businesses.isEmpty()) { "Owned cleanup has not converged" }
            phase = PeerSessionPhase.Closed; registry.sessions.remove(id); registry.changed()
        }
        private fun ensureCurrent() { check(registry.sessions[id] === this) { "Session owner is no longer current" } }
        private fun ensureAccepting() { ensureCurrent(); check(phase !in listOf(PeerSessionPhase.Closing, PeerSessionPhase.Closed, PeerSessionPhase.Failed)) { "Session no longer accepts bindings" } }
    }
    class ConnectionBinding internal constructor(internal val owner: SessionHandle, val snapshot: SessionConnectionSnapshot)
}
