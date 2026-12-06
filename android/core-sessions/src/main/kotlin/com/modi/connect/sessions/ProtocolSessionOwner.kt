package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.channels.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect

/** Native consumer of one two-party protocol session, never discovery/connect/pair or wire decoding.
 * Caller obtains the physical owner through confirmed-target/listener policy. Own topology, not another Session's. */
class ProtocolSessionOwner private constructor(
    private val session: SessionRegistry.SessionHandle,
    private val connection: ConnectionLeasePool.ConnectionOwner,
    private val protocol: IProtocolControl,
    private val revokeCompanions: suspend (ProtocolSessionBinding) -> Unit,
) {
    private val gate = Any()
    private val lifetime = Job()
    private val additionalPaths = ArrayList<Pair<ConnectionLeasePool.ConnectionOwner, IProtocolConnectionUsage>>()
    private var protocolOwnerId: PluginInstanceId? = null
    private var sessionResources: IResourceScope? = null
    private var bytes: IProtocolConnectionUsage? = null
    private var lease: IProtocolSessionLease? = null
    private var opening: Deferred<Unit>? = null
    private var monitor: Deferred<Unit>? = null
    private var closing: Deferred<Unit>? = null
    private var closed = false
    private var failure: PluginFailure? = null
    private var capabilityPublication: ProtocolLocalCapabilityPublication? = null
    private var capabilityOpening: Deferred<Unit>? = null
    private val channels = ProtocolSessionChannels(
        session,
        ::selectActiveConnectionOwner,
        ::channelAuthority,
        { diagnostic -> synchronized(gate) { failure = PluginFailure(PluginFailureCode.InternalFailure, diagnostic) } },
        lifetime,
        gate,
    )
    private var businessReservations = 0

    companion object {
        suspend fun open(
            sessions: SessionRegistry,
            connection: ConnectionLeasePool.ConnectionOwner,
            remote: PeerId,
            sessionOwner: PluginInstanceId,
            protocolOwner: PluginInstanceId,
            protocol: IProtocolControl,
            resources: IResourceScope,
            revokeCompanions: suspend (ProtocolSessionBinding) -> Unit,
            bind: (suspend (ProtocolSessionBinding, IProtocolConnectionUsage) -> IProtocolSessionLease)? = null,
        ): ProtocolSessionOwner {
            currentCoroutineContext().ensureActive()
            val owner = ProtocolSessionOwner(sessions.open(remote, sessionOwner), connection, protocol, revokeCompanions)
            val task = synchronized(owner.gate) {
                owner.operation { owner.openCore(connection, protocolOwner, resources, bind) }.also { owner.opening = it }
            }
            try {
                task.start()
                task.await()
                synchronized(owner.gate) { check(owner.closing == null) { "Session revoked during initialization" } }
                return owner
            } catch (opening: Exception) {
                withContext(NonCancellable) { try { owner.close() } catch (cleanup: Exception) { opening.addSuppressed(cleanup) } }
                throw opening
            }
        }
    }

    private fun hasActiveTransportUsageLocked(): Boolean =
        bytes?.isActive == true || additionalPaths.any { it.second.isActive }

    private fun selectActiveConnectionOwner(): ConnectionLeasePool.ConnectionOwner = synchronized(gate) {
        if (bytes?.isActive == true) connection
        else additionalPaths.firstOrNull { it.second.isActive }?.first ?: connection
    }

    private fun channelAuthority(): ChannelAuthority = synchronized(gate) {
        val use = bytes
        val active = lease
        check(closing == null && !closed && failure == null && use != null && hasActiveTransportUsageLocked() &&
            active != null && protocol.isCurrentAuthenticated(use.binding)) {
            "Current protocol Channel authority unavailable"
        }
        ChannelAuthority(use.binding, active)
    }

    suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
        direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease = channels.open(owner, request, channel, purpose, direction, resources)
    suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId, purpose: CapabilityId,
        direction: ChannelFlowDirection, allowedProviders: List<TransportProviderId>, resources: IResourceScope): IChannelLease =
        channels.open(owner, request, channel, purpose, direction, allowedProviders, resources)

    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
            try { body() } finally { root.complete() }
        }
    }

    private suspend fun <T> owned(body: suspend () -> T): T = coroutineScope {
        val handle = lifetime.invokeOnCompletion { cancel(CancellationException("Protocol session closing")) }
        try { ensureActive(); body() } finally { handle.dispose() }
    }

    private suspend fun openCore(
        connection: ConnectionLeasePool.ConnectionOwner,
        protocolOwner: PluginInstanceId,
        resources: IResourceScope,
        bind: (suspend (ProtocolSessionBinding, IProtocolConnectionUsage) -> IProtocolSessionLease)?,
    ) = owned {
        val use = connection.acquireProtocolUsage(resources, session, protocolOwner)
        synchronized(gate) {
            bytes = use
            protocolOwnerId = protocolOwner
            sessionResources = resources
        }
        resources.defer { close() } // LIFO before byte release.
        currentCoroutineContext().ensureActive()
        val active = if (bind != null) bind(use.binding, use) else protocol.openSession(use.binding, use)
        synchronized(gate) { lease = active }
        val snapshot = active.getSnapshot()
        check(snapshot.binding == use.binding && snapshot.phase == ProtocolSessionPhase.Authenticated && protocol.isCurrentAuthenticated(use.binding)) {
            "Protocol did not authenticate the exact owned binding"
        }
        currentCoroutineContext().ensureActive()
        synchronized(gate) { monitor = operation { observe(active, use.binding) }.also { it.start() } }
    }

    fun getSnapshot(): ProtocolSessionSnapshot = synchronized(gate) {
        val use = checkNotNull(bytes) { "No protocol binding allocated" }
        if (closed) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Closed, emptyList(), failure)
        failure?.let { return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Failed, emptyList(), it) }
        if (closing != null) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Closing, emptyList())
        val snapshot = lease?.getSnapshot()
        if (snapshot == null || snapshot.binding != use.binding) return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Authenticating, emptyList())
        if (snapshot.phase == ProtocolSessionPhase.Authenticated && (!hasActiveTransportUsageLocked() || !protocol.isCurrentAuthenticated(use.binding)))
            return@synchronized ProtocolSessionSnapshot(use.binding, ProtocolSessionPhase.Revoked, emptyList(), PluginFailure(PluginFailureCode.Unauthorized, "Protocol authority revoked"))
        ProtocolSessionSnapshot(snapshot.binding, snapshot.phase, snapshot.peerCapabilities, snapshot.failure, snapshot.activePaths)
    }

    fun getAuthorizationMode(): ProtocolAuthorizationMode? = synchronized(gate) {
        val snapshot = getSnapshot()
        if (snapshot.phase == ProtocolSessionPhase.Authenticated) {
            (lease as? IProtocolAuthorizationStatus)?.getCurrentAuthorizationMode(snapshot.binding)
        } else null
    }

    fun getTemporaryDeadlineMonotonicUs(): Long? = synchronized(gate) {
        val snapshot = getSnapshot()
        if (snapshot.phase == ProtocolSessionPhase.Authenticated) {
            (lease as? IProtocolAuthorizationStatus)?.getTemporaryDeadlineMonotonicUs(snapshot.binding)
        } else null
    }

    fun getLongTermPeer(): PeerId? = synchronized(gate) {
        val snapshot = getSnapshot()
        if (snapshot.phase == ProtocolSessionPhase.Authenticated &&
            (lease as? IProtocolAuthorizationStatus)?.getCurrentAuthorizationMode(snapshot.binding) == ProtocolAuthorizationMode.LongTerm
        ) snapshot.binding.expectedPeer else null
    }

    suspend fun attachPath(candidateConnection: ConnectionLeasePool.ConnectionOwner): ProtocolVerifiedPathSnapshot = owned {
        val (multiPath, resources, protoOwner) = synchronized(gate) {
            channelAuthority()
            val control = lease as? IProtocolSessionMultiPathControl
            if (control == null || control.binding != checkNotNull(bytes).binding) {
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_MULTIPATH")
            }
            Triple(control, checkNotNull(sessionResources), checkNotNull(protocolOwnerId))
        }
        val usage = candidateConnection.acquireProtocolUsage(resources, session, protoOwner)
        try {
            val verified = multiPath.attachPath(usage)
            synchronized(gate) {
                additionalPaths.removeAll { !it.second.isActive }
                additionalPaths.add(candidateConnection to usage)
            }
            verified
        } catch (error: Throwable) {
            withContext(NonCancellable) { try { usage.release() } catch (_: Throwable) {} }
            throw error
        }
    }

    suspend fun detachPath(connectionId: ConnectionId): Boolean {
        currentCoroutineContext().ensureActive()
        val multiPath = synchronized(gate) {
            if (closing != null || closed) return@synchronized null
            val control = lease as? IProtocolSessionMultiPathControl
            if (control == null || control.binding != bytes?.binding) null else control
        } ?: return false
        val detached = multiPath.detachPath(connectionId)
        synchronized(gate) {
            additionalPaths.removeAll { it.second.binding.connectionId == connectionId || !it.second.isActive }
        }
        return detached
    }

    suspend fun requestRekey() {
        currentCoroutineContext().ensureActive()
        val multiPath = synchronized(gate) {
            channelAuthority()
            val control = lease as? IProtocolSessionMultiPathControl
            if (control == null || control.binding != checkNotNull(bytes).binding) {
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_REKEY")
            }
            control
        }
        multiPath.requestRekey()
    }

    /** Native product callback; initial publication is joined before business admission. */
    suspend fun publishLocalCapabilities(read: () -> List<ProvidedService>, resources: IResourceScope) {
        val task = synchronized(gate) {
            val snapshot = getSnapshot()
            val profile = lease as? IProtocolLocalCapabilities
            if (capabilityOpening != null || snapshot.phase != ProtocolSessionPhase.Authenticated || profile?.binding != snapshot.binding)
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_LOCAL_CAPABILITY_PROFILE")
            val publication = ProtocolLocalCapabilityPublication(profile, snapshot.binding,
                { getSnapshot().phase == ProtocolSessionPhase.Authenticated },
                { error -> synchronized(gate) { failure = PluginFailure(PluginFailureCode.Unavailable, "local-capabilities:${error.javaClass.simpleName}") }; beginClose(); Unit })
            capabilityPublication = publication
            operation { owned { publication.start(read, resources) } }.also { capabilityOpening = it; it.start() }
        }
        task.await()
    }

    fun getCompanionSession(): IProtocolCompanionSession? {
        val snapshot = getSnapshot()
        if (snapshot.phase != ProtocolSessionPhase.Authenticated || snapshot.peerCapabilities.none { it.capabilityId.value == "plugin.install-coordination" && it.contractVersion == "0.1.0" }) return null
        return synchronized(gate) {
            val profile = lease as? IProtocolCompanionSession ?: return@synchronized null
            require(profile.binding == snapshot.binding) { "Companion profile belongs to another Session" }
            profile
        }
    }

    private suspend fun observe(active: IProtocolSessionLease, binding: ProtocolSessionBinding) {
        try {
            owned { active.watch().collect { snapshot ->
                if (snapshot.binding == binding && snapshot.phase == ProtocolSessionPhase.Recovering && snapshot.failure == null)
                    return@collect
                if (snapshot.binding != binding || snapshot.phase != ProtocolSessionPhase.Authenticated || !protocol.isCurrentAuthenticated(binding)) {
                    synchronized(gate) { failure = snapshot.failure }; beginClose(); throw CancellationException("Protocol authority changed")
                }
            } }
            if (lifetime.isActive) {
                synchronized(gate) { failure = PluginFailure(PluginFailureCode.Unavailable, "Protocol state stream ended") }; beginClose()
            }
        } catch (cancelled: CancellationException) {
            if (lifetime.isActive && synchronized(gate) { closing == null }) {
                synchronized(gate) { failure = PluginFailure(PluginFailureCode.Unavailable, "Protocol state subscription cancelled") }; beginClose()
            }
        } catch (error: Exception) {
            synchronized(gate) { failure = PluginFailure(PluginFailureCode.InternalFailure, "protocol-state:${error.javaClass.simpleName}") }; beginClose()
        }
    }

    private fun beginClose(): Deferred<Unit> = synchronized(gate) {
        closing ?: operation { closeCore() }.also { closing = it; it.start() }
    }

    /** Native reservation includes prepared instances which have not opened a Channel yet. */
    fun reserveBusinessBinding(): AutoCloseable = synchronized(gate) {
        channelAuthority()
        if (businessReservations >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
        businessReservations++
        val released = java.util.concurrent.atomic.AtomicBoolean()
        AutoCloseable { if (released.compareAndSet(false, true)) synchronized(gate) { businessReservations-- } }
    }

    suspend fun tryCloseIdle(): Boolean {
        currentCoroutineContext().ensureActive()
        val task = synchronized(gate) {
            if (closing == null && !closed && (businessReservations != 0 || !channels.isIdle)) return false
            beginClose()
        }
        task.start(); task.await(); return true
    }

    suspend fun close() { val task = beginClose(); task.start(); task.await() }

    private suspend fun closeCore() {
        val failures = mutableListOf<Exception>()
        lifetime.cancel()
        opening?.let { try { it.await() } catch (_: Exception) { } }
        capabilityOpening?.let { try { it.await() } catch (_: Exception) { } }
        capabilityPublication?.let { try { it.close() } catch (error: Exception) { failures.add(error) } }
        monitor?.let { try { it.await() } catch (error: Exception) { failures.add(error) } }
        bytes?.let { try { revokeCompanions(it.binding) } catch (error: Exception) { failures.add(error) } }
        failures.addAll(channels.closeAll())
        lease?.let { try { it.close() } catch (error: Exception) { failures.add(error) } }
        val extraUsages = synchronized(gate) {
            additionalPaths.map { it.second }.also { additionalPaths.clear() }
        }
        for (extra in extraUsages) {
            try { extra.release() } catch (error: Exception) { failures.add(error) }
        }
        bytes?.let { try { it.release() } catch (error: Exception) { failures.add(error) } }
        if (failures.isNotEmpty()) {
            val reason = PluginFailure(PluginFailureCode.CleanupIncomplete, "Protocol session cleanup did not converge")
            synchronized(gate) { failure = reason }; session.markFailed(reason)
            throw IllegalStateException(reason.diagnostic).also { result -> failures.forEach(result::addSuppressed) }
        }
        try { session.requestClose(); session.completeClose() }
        catch (error: Exception) {
            val reason = PluginFailure(PluginFailureCode.CleanupIncomplete, "Session topology cleanup did not converge")
            synchronized(gate) { failure = reason }; session.markFailed(reason); throw IllegalStateException(reason.diagnostic, error)
        }
        synchronized(gate) { closed = true }
    }
}
