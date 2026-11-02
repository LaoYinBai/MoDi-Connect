package com.modi.connect.peers

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import java.time.Duration
import java.time.Instant
import java.util.Collections
import java.util.UUID

/** Core-owned facts. Discovery is never authority to connect, authenticate, or mutate a Session. */
class PeerDirectory private constructor(private val clock: () -> Instant, private val memory: IPeerMemoryStore) : IPeerDirectory {
    constructor(clock: () -> Instant = { Instant.now() }) : this(clock, InMemoryPeerMemoryStore())
    constructor(memory: IPeerMemoryStore) : this({ Instant.now() }, memory)
    private val gate = Any()
    private val updates = PeerUpdateHub(gate, ::getSnapshot)
    private var closed = false
    private val sources = mutableMapOf<TransportProviderId, Source>()
    private val observations = mutableMapOf<Pair<TransportProviderId, String>, Observation>()
    private var revision = 0L
    private val targets = mutableMapOf<UUID, ConfirmedPeerTarget>()
    private val invitationExpiry = mutableMapOf<UUID, Instant>()

    fun openSource(provider: TransportProviderId): Source = synchronized(gate) {
        check(!closed) { "Peer provider released" }
        require(TransportProviderId.tryParse(provider.value) != null)
        check(sources.size < 128 || provider in sources) { "Source budget exceeded" }
        val old = sources[provider]
        val generation = old?.generation?.next() ?: ExecutionGeneration.from(1)
        old?.closed = true
        observations.keys.removeAll { it.first == provider }
        Source(this, provider, generation).also { sources[provider] = it; changed() }
    }
    fun rememberPeer(id: PeerId, alias: String?) = synchronized(gate) {
        check(!closed) { "Peer provider released" }
        validatePeer(id)
        require(alias == null || (alias.length <= 128 && alias.none(Char::isISOControl)))
        memory.remember(id, alias); changed(); Unit
    }
    fun revokePeer(id: PeerId) = synchronized(gate) {
        check(!closed) { "Peer provider released" }
        validatePeer(id)
        if (memory.getPeers().any { it.id == id }) { memory.revoke(id); changed() }; Unit
    }
    fun confirmTarget(owner: PluginInstanceId, id: UUID): UUID = synchronized(gate) {
        check(!closed) { "Peer provider released" }
        require(owner.value != UUID(0, 0)) { "A host-bound requester is required" }
        check(targets.size < 1024) { "Confirmation budget exceeded" }
        check(targets.values.count { it.ownerId == owner } < 32) { "Requester confirmation budget exceeded" }
        val value = observations.values.singleOrNull { it.snapshot.id == id && it.snapshot.expiresAt > clock() }?.snapshot
            ?: error("Candidate is no longer available")
        val confirmation = UUID.randomUUID()
        targets[confirmation] = ConfirmedPeerTarget(confirmation, owner, value.id, value.provider, value.endpoint, value.claimedPeer,
            value.generation, TargetAvailability.Available); changed(); confirmation
    }
    /** Native invitation target only; no trust, authentication, connection or discovery source replacement. */
    fun confirmInvitationTarget(owner: PluginInstanceId, peer: PeerId, selected: com.modi.connect.core.protocols.ProtocolInvitationEndpoint, expiresAt: Instant): UUID = synchronized(gate) {
        check(!closed) { "Peer provider released" }; validatePeer(peer); val now = clock()
        require(owner.value != UUID(0, 0) && TransportProviderId.tryParse(selected.provider.value) != null && selected.endpoint.value.isNotBlank() && expiresAt > now && expiresAt <= now.plusSeconds(600))
        check(targets.size < 1024 && targets.values.count { it.ownerId == owner } < 32) { "Confirmation budget exceeded" }
        val id = UUID.randomUUID()
        targets[id] = ConfirmedPeerTarget(id, owner, UUID(0, 0), selected.provider, selected.endpoint, peer, ExecutionGeneration.from(revision + 1), TargetAvailability.Available)
        invitationExpiry[id] = expiresAt; changed(); id
    }
    fun clearTarget(owner: PluginInstanceId, id: UUID) = synchronized(gate) {
        val selected = targets[id] ?: return@synchronized
        if (selected.ownerId != owner) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        targets.remove(id); invitationExpiry.remove(id); changed(); Unit
    }
    fun createView(caller: PluginInstanceId): IPeerDirectory {
        require(caller.value != UUID(0, 0))
        return object : IPeerDirectory {
            override fun getSnapshot(): PeerDirectorySnapshot {
                val all = this@PeerDirectory.getSnapshot()
                return all.copy(targets = Collections.unmodifiableList(all.targets.filter { it.ownerId == caller }))
            }
        }
    }
    fun expireObservations() = synchronized(gate) {
        if (closed) return@synchronized
        val expired = observations.filterValues { it.snapshot.expiresAt <= clock() }.keys.toList()
        expired.forEach(observations::remove)
        val expiredInvitations = invitationExpiry.filterValues { it <= clock() }.keys.toList()
        expiredInvitations.forEach(invitationExpiry::remove)
        if (expired.isNotEmpty() || expiredInvitations.isNotEmpty()) changed(); Unit
    }
    override fun getSnapshot(): PeerDirectorySnapshot = synchronized(gate) {
        expireObservations()
        snapshotCore()
    }
    private fun snapshotCore(): PeerDirectorySnapshot {
        val now = clock()
        val seen = observations.values.map { it.snapshot }.filter { it.expiresAt > now }.sortedBy { it.id.toString() }
        val selected = targets.values.map { selected -> selected.copy(availability =
            if (!closed && (invitationExpiry[selected.confirmationId]?.let { it > now } ?: seen.any { it.id == selected.observationId && it.generation == selected.generation &&
                    it.endpoint == selected.endpoint && it.claimedPeer == selected.expectedPeer })) TargetAvailability.Available
            else TargetAvailability.Unavailable) }
        return PeerDirectorySnapshot(revision, memory.getPeers(), Collections.unmodifiableList(seen), Collections.unmodifiableList(selected))
    }
    fun createUpdatesView(caller: PluginInstanceId, resources: IResourceScope): IPeerUpdates {
        require(caller.value != UUID(0, 0)); return updates.createView(caller, resources)
    }
    fun createCommandsView(caller: PluginInstanceId, resources: IResourceScope): IPeerTargetCommands {
        require(caller.value != UUID(0, 0)); return PeerTargetCommandsView(this, caller, resources)
    }
    fun close() = synchronized(gate) {
        if (!closed) {
            closed = true; sources.values.forEach { it.closed = true }; observations.clear(); invitationExpiry.clear(); try { changed() } finally { updates.close() }
        }
    }
    private fun changed() {
        revision++
        if (updates.hasSubscribers) updates.publish(snapshotCore())
    }
    private fun validatePeer(id: PeerId) {
        require(PeerId.tryParse(id.value) != null && id.value.none(Char::isISOControl))
    }
    private fun observe(source: Source, key: String, version: Long, endpoint: TransportEndpoint, name: String?, claim: PeerId?, ttl: Duration) {
        require(key.length in 1..128 && key.none(Char::isISOControl) && version > 0 && ttl > Duration.ZERO && ttl <= Duration.ofMinutes(10))
        require(name == null || (name.length <= 128 && name.none(Char::isISOControl)))
        require(endpoint.value.isNotBlank()); claim?.let(::validatePeer)
        synchronized(gate) {
            ensureCurrent(source)
            if (source.revisions[key]?.let { version <= it } == true) return
            check(source.revisions.size < 1024 || key in source.revisions) { "Source key budget exceeded" }
            val mapKey = source.provider to key; val old = observations[mapKey]
            check(observations.size < 1024 || old != null) { "Observation budget exceeded" }
            source.revisions[key] = version
            observations[mapKey] = Observation(version, PeerObservationSnapshot(old?.snapshot?.id ?: UUID.randomUUID(),
                source.provider, endpoint, name, claim, source.generation, clock().plus(ttl)))
            changed()
        }
    }
    private fun lost(source: Source, key: String, version: Long) {
        require(key.length in 1..128 && key.none(Char::isISOControl) && version > 0)
        synchronized(gate) {
            ensureCurrent(source)
            if (source.revisions[key]?.let { version <= it } == true) return
            check(source.revisions.size < 1024 || key in source.revisions) { "Source key budget exceeded" }
            source.revisions[key] = version
            if (observations.remove(source.provider to key) != null) changed()
        }
    }
    private fun close(source: Source) = synchronized(gate) {
        if (!source.closed) {
            source.closed = true
            observations.keys.removeAll { it.first == source.provider }
            changed()
        }
    }
    private fun ensureCurrent(source: Source) { check(!source.closed && sources[source.provider] === source) { "Discovery source generation was released" } }
    private data class Observation(val revision: Long, val snapshot: PeerObservationSnapshot)
    class Source internal constructor(private val directory: PeerDirectory, internal val provider: TransportProviderId,
        internal val generation: ExecutionGeneration) : AutoCloseable {
        internal var closed = false
        internal val revisions = mutableMapOf<String, Long>()
        fun observe(key: String, revision: Long, endpoint: TransportEndpoint, name: String?, claimedPeer: PeerId? = null,
            ttl: Duration = Duration.ofMinutes(2)) = directory.observe(this, key, revision, endpoint, name, claimedPeer, ttl)
        fun lost(key: String, revision: Long) = directory.lost(this, key, revision)
        override fun close() = directory.close(this)
    }
}
