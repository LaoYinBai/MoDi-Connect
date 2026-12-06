package com.modi.connect.sessions

import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import java.util.UUID
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicLong

/** Native-only dispatch. Claims/endpoints are not authenticated identity; passive discovery never calls connect. */
class ConfirmedConnectionDispatcher(private val peers: IPeerDirectory, private val transports: TransportRuntime,
    private val pool: ConnectionLeasePool, private val sessions: SessionDirectoryPlugin, private val protocol: IProtocolControl,
    private val confirmInvitation: ((PluginInstanceId, com.modi.connect.core.connectivity.PeerId, ProtocolInvitationEndpoint, java.time.Instant) -> UUID)? = null,
    private val isCurrentCaller: (PluginInstanceId) -> Boolean) : IPlugin {
    private val gate = Any(); private val pending = mutableMapOf<UUID, IChildResourceScope>()
    private val confirmedInvitations = mutableMapOf<UUID, ByteArray>()
    private var pairing: ProtocolPairingConsumer? = null
    private var resources: IResourceScope? = null; private var closing = false; private val generation = AtomicLong()
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.connections"), "modi.core", "0.1.0", "^0.1.13",
            roles = listOf(PluginRole.CoreService), packageDependencies = listOf("core.sessions", "core.transports").map { PackageDependency(PluginId.parse(it), "*") })
    }
    override suspend fun initialize(context: IPluginContext) { currentCoroutineContext().ensureActive(); resources = context.resources; pairing = ProtocolPairingConsumer(protocol, transports, context.resources) { synchronized(gate) { !closing } && isCurrentCaller(it) }; context.resources.defer { release() } }
    private fun require(caller: PluginInstanceId, id: UUID): ConfirmedPeerTarget {
        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val target = peers.getSnapshot().targets.singleOrNull { it.confirmationId == id && it.ownerId == caller && it.availability == TargetAvailability.Available }
        if (target == null) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        return target
    }
    suspend fun connect(caller: PluginInstanceId, confirmation: UUID): ProtocolSessionOwner =
        connectCore(caller, { requireExplicitTarget(caller, confirmation, null) }, ConnectionIntent.ExplicitTarget)

    suspend fun connectSas(caller: PluginInstanceId, confirmation: UUID, mode: ProtocolAuthorizationMode): ProtocolSessionOwner =
        connectCore(caller, { requireExplicitTarget(caller, confirmation, null) }, ConnectionIntent.ExplicitTarget, sasMode = mode)

    suspend fun connectPake(
        caller: PluginInstanceId,
        confirmation: UUID,
        parameters: ByteArray,
        code: PakeSecretCode,
        mode: ProtocolAuthorizationMode,
    ): ProtocolSessionOwner {
        require(parameters.size in 46..301 && parameters.copyOfRange(0, 16).any { it != 0.toByte() }) {
            "Invalid PAKE prover parameters"
        }
        return connectCore(
            caller,
            { requireExplicitTarget(caller, confirmation, null) },
            ConnectionIntent.ExplicitTarget,
            pakeMode = mode,
            pakeParameters = parameters.copyOf(),
            pakeSecret = code,
        )
    }

    suspend fun attachSessionPath(
        caller: PluginInstanceId,
        session: com.modi.connect.core.connectivity.SessionId,
        confirmation: UUID,
    ): ProtocolVerifiedPathSnapshot {
        currentCoroutineContext().ensureActive()
        val target = requireExplicitTarget(caller, confirmation, null)
        val owner = sessions.findAuthenticatedSession(session)
        val sessionPeer = owner.getSnapshot().binding.expectedPeer
        if (target.expectedPeer != null && target.expectedPeer != sessionPeer) {
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
        }
        val call = synchronized(gate) {
            if (closing || resources == null || pending.size >= 128 || confirmation in pending) {
                throw ServiceAccessException(PluginFailureCode.Unavailable)
            }
            resources!!.createChild().also { pending[confirmation] = it }
        }
        var attached: ProtocolVerifiedPathSnapshot? = null
        var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                var wire: ITransportConnection? = null
                var registered: ConnectionLeasePool.ConnectionOwner? = null
                try {
                    if (requireExplicitTarget(caller, confirmation, null) != target) {
                        throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    }
                    val attemptGeneration = ExecutionGeneration.from(generation.incrementAndGet())
                    wire = transports.connect(
                        target.provider,
                        TransportConnectRequest(sessionPeer, target.endpoint, ConnectionIntent.ExplicitTarget, attemptGeneration),
                    )
                    currentCoroutineContext().ensureActive()
                    if (requireExplicitTarget(caller, confirmation, null) != target) {
                        throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    }
                    registered = pool.register(sessionPeer, wire)
                    wire = null
                    attached = owner.attachPath(registered)
                } catch (error: Throwable) {
                    failure = error
                    withContext(NonCancellable) {
                        if (registered != null) registered.revoke(PluginFailure(PluginFailureCode.Unavailable, "Candidate path attach failed"))
                        else wire?.close()
                    }
                }
            }
            try { work.awaitCompletion() }
            finally { withContext(NonCancellable) { call.release() } }
            failure?.let { throw it }
            return checkNotNull(attached)
        } finally {
            withContext(NonCancellable) { call.release() }
            synchronized(gate) { pending.remove(confirmation) }
        }
    }

    suspend fun acceptSessionPath(
        caller: PluginInstanceId,
        session: com.modi.connect.core.connectivity.SessionId,
        provider: TransportProviderId,
    ): ProtocolVerifiedPathSnapshot {
        currentCoroutineContext().ensureActive()
        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val owner = sessions.findAuthenticatedSession(session)
        val sessionPeer = owner.getSnapshot().binding.expectedPeer
        val id = UUID.randomUUID()
        val call = synchronized(gate) {
            if (closing || resources == null || pending.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
            resources!!.createChild().also { pending[id] = it }
        }
        var attached: ProtocolVerifiedPathSnapshot? = null
        var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                try {
                    var acceptedFirst = false
                    transports.accept(provider).collect { wire ->
                        if (acceptedFirst) {
                            withContext(NonCancellable) { wire.close() }
                            return@collect
                        }
                        acceptedFirst = true
                        var registered: ConnectionLeasePool.ConnectionOwner? = null
                        try {
                            if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                            registered = pool.register(sessionPeer, wire)
                            attached = owner.attachPath(registered)
                        } catch (error: Throwable) {
                            failure = error
                            withContext(NonCancellable) {
                                if (registered != null) registered.revoke(PluginFailure(PluginFailureCode.Unavailable, "Incoming candidate path attach failed"))
                                else wire.close()
                            }
                        }
                        throw CancellationException("First candidate path handled")
                    }
                    if (!acceptedFirst) failure = java.io.EOFException("Transport listener ended before accepting a candidate path")
                } catch (done: CancellationException) {
                    if (done.message != "First candidate path handled") throw done
                }
            }
            try { work.awaitCompletion() }
            finally { withContext(NonCancellable) { call.release() } }
            failure?.let { throw it }
            return checkNotNull(attached)
        } finally {
            withContext(NonCancellable) { call.release() }
            synchronized(gate) { pending.remove(id) }
        }
    }

    suspend fun detachSessionPath(
        caller: PluginInstanceId,
        session: com.modi.connect.core.connectivity.SessionId,
        connectionId: ConnectionId,
    ): Boolean {
        currentCoroutineContext().ensureActive()
        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val owner = sessions.findAuthenticatedSession(session)
        return owner.detachPath(connectionId)
    }

    private suspend fun connectCore(
        caller: PluginInstanceId,
        authorize: () -> ConfirmedPeerTarget,
        intent: ConnectionIntent,
        invitationPresentation: String? = null,
        sasMode: ProtocolAuthorizationMode? = null,
        pakeMode: ProtocolAuthorizationMode? = null,
        pakeParameters: ByteArray? = null,
        pakeSecret: PakeSecretCode? = null,
    ): ProtocolSessionOwner {
        currentCoroutineContext().ensureActive(); val target = authorize(); val confirmation = target.confirmationId; val expectedPeer = target.expectedPeer; val status = protocol.getSnapshot()
        val qr = invitationPresentation != null
        fun supports(id: String) = status.supportedFeatures.any { it.capabilityId.value == id && it.contractVersion == "0.1.0" }
        if (status.failure != null || !(supports("protocol.sessions") || qr && supports("protocol.qr-admission")))
            throw ProtocolCapabilityUnavailableException(status.failure?.diagnostic ?: "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION")
        val needsAdmission = supports("protocol.admission") || intent != ConnectionIntent.TrustedReconnect || expectedPeer == null
        if (needsAdmission) sessions.requireAdmission(qr)
        val call = synchronized(gate) {
            if (closing || resources == null || pending.size >= 128 || confirmation in pending) throw ServiceAccessException(PluginFailureCode.Unavailable)
            resources!!.createChild().also { pending[confirmation] = it }
        }
        var result: ProtocolSessionOwner? = null; var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                var wire: ITransportConnection? = null; var registered: ConnectionLeasePool.ConnectionOwner? = null; var opened: ProtocolSessionOwner? = null
                try {
                    if (authorize() != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    val attemptGeneration = ExecutionGeneration.from(generation.incrementAndGet())
                    wire = transports.connect(target.provider, TransportConnectRequest(expectedPeer, target.endpoint,
                        intent, attemptGeneration))
                    currentCoroutineContext().ensureActive()
                    if (authorize() != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    if (!needsAdmission) {
                        registered = pool.register(expectedPeer, wire)
                        opened = sessions.openRegisteredConnection(registered, expectedPeer)
                    } else {
                        val admissionWire = wire
                        wire = null // Admission now owns failed-attempt cleanup.
                        opened = sessions.admitConnection(
                            admissionWire, expectedPeer, attemptGeneration, false,
                            invitationPresentation, sasMode, pakeMode, pakeParameters, pakeSecret,
                        )
                    }
                    currentCoroutineContext().ensureActive()
                    if (authorize() != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    currentCoroutineContext().ensureActive()
                    result = opened
                } catch (error: Throwable) {
                    failure = error
                    withContext(NonCancellable) {
                        try {
                            if (opened != null) opened.close()
                            else if (registered != null) registered.revoke(PluginFailure(PluginFailureCode.Unavailable, "Confirmed connection failed"))
                            else wire?.close()
                        } catch (cleanup: Throwable) { cleanup.addSuppressed(error); throw cleanup }
                    }
                }
            }
            try { work.awaitCompletion() }
            finally { withContext(NonCancellable) { call.release() } }
            synchronized(gate) { pending.remove(confirmation) }
            failure?.let { throw it }
            val transferred = checkNotNull(result); authorize(); rememberConnected(caller, target, transferred); return transferred
        } catch (error: Throwable) {
            withContext(NonCancellable) { result?.close(); call.release() }
            synchronized(gate) { pending.remove(confirmation) }
            throw error
        }
    }
    private data class CompletedTarget(val caller: PluginInstanceId, val target: ConfirmedPeerTarget, val session: ProtocolSessionOwner)
    private val connected = mutableMapOf<ConnectionId, CompletedTarget>()
    private val retainedTargets = mutableSetOf<RetainedTarget>()
    class RetainedTarget internal constructor(internal val caller: PluginInstanceId, internal val target: ConfirmedPeerTarget) : IHostControl {
        val provider get() = target.provider
        val verifiedPeer get() = checkNotNull(target.expectedPeer)
    }
    private fun rememberConnected(caller: PluginInstanceId, target: ConfirmedPeerTarget, session: ProtocolSessionOwner) = synchronized(gate) {
        connected.entries.removeAll { it.value.session.getSnapshot().phase == ProtocolSessionPhase.Closed }
        if (closing || connected.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
        connected[session.getSnapshot().binding.connectionId] = CompletedTarget(caller, target, session)
    }
    fun retainAuthenticatedTarget(caller: PluginInstanceId, confirmation: UUID, session: ProtocolSessionOwner): RetainedTarget {
        val state = session.getSnapshot()
        if (session.getLongTermPeer() != state.binding.expectedPeer) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        return synchronized(gate) {
            val completed = connected[state.binding.connectionId]
            if (closing || retainedTargets.size >= 128 || state.phase != ProtocolSessionPhase.Authenticated || !protocol.isCurrentAuthenticated(state.binding) ||
                !isCurrentCaller(caller) || completed == null || completed.caller != caller || completed.target.confirmationId != confirmation || completed.session !== session ||
                peers.getSnapshot().peers.none { it.id == state.binding.expectedPeer && it.trust == PeerTrustState.Remembered }) throw ServiceAccessException(PluginFailureCode.Unauthorized)
            RetainedTarget(caller, completed.target.copy(confirmationId = UUID.randomUUID(), expectedPeer = state.binding.expectedPeer)).also { retainedTargets.add(it) }
        }
    }
    private fun requireRetained(caller: PluginInstanceId, target: RetainedTarget): ConfirmedPeerTarget = synchronized(gate) {
        if (closing || target !in retainedTargets || target.caller != caller || !isCurrentCaller(caller) ||
            peers.getSnapshot().peers.none { it.id == target.target.expectedPeer && it.trust == PeerTrustState.Remembered }) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        target.target
    }
    suspend fun connectRetained(caller: PluginInstanceId, target: RetainedTarget): ProtocolSessionOwner = connectCore(caller, { requireRetained(caller, target) }, ConnectionIntent.TrustedReconnect)
    fun releaseRetainedTarget(caller: PluginInstanceId, target: RetainedTarget) = synchronized(gate) {
        if (target.caller != caller) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        retainedTargets.remove(target); Unit
    }
    suspend fun readInvitation(caller: PluginInstanceId, presentation: String): ProtocolInvitationTarget =
        (pairing ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).read(caller, presentation)
    suspend fun prepareInvitation(caller: PluginInstanceId, localPeer: com.modi.connect.core.connectivity.PeerId,
        providers: List<TransportProviderId>, mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm): OwnedInvitation {
        val consumer = pairing ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        consumer.checkAvailable(caller) // No Group/radio creation when the approved protocol lacks invitations.
        require(providers.size in 1..8 && providers.distinct().size == providers.size)
        val endpoints = providers.flatMap { provider -> transports.prepareLocalEndpoints(provider).map { ProtocolInvitationEndpoint(provider, it) } }
        return consumer.create(caller, localPeer, endpoints, mode)
    }
    suspend fun confirmInvitation(caller: PluginInstanceId, presentation: String, selected: ProtocolInvitationEndpoint): UUID {
        val consumer = pairing ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        consumer.checkAvailable(caller)
        val target = consumer.read(caller, presentation)
        consumer.checkAvailable(caller)
        if (selected !in target.endpoints || !isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        currentCoroutineContext().ensureActive()
        val digest = invitationDigest(presentation)
        return synchronized(gate) {
            if (closing) throw ServiceAccessException(PluginFailureCode.Unavailable)
            val current = peers.getSnapshot().targets.map { it.confirmationId }.toSet()
            confirmedInvitations.keys.retainAll(current)
            if (confirmedInvitations.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable)
            val id = (confirmInvitation ?: throw ServiceAccessException(PluginFailureCode.Unavailable))(caller, target.expectedPeer, selected, target.expiresAt)
            confirmedInvitations[id] = digest
            id
        }
    }
    private fun invitationDigest(presentation: String): ByteArray =
        useInvitationBytes(presentation) { MessageDigest.getInstance("SHA-256").digest(it) }
    suspend fun connectInvitation(caller: PluginInstanceId, confirmation: UUID, presentation: String): ProtocolSessionOwner {
        (pairing ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).checkAvailable(caller)
        val digest = invitationDigest(presentation)
        return connectCore(caller, { requireExplicitTarget(caller, confirmation, digest) }, ConnectionIntent.ExplicitTarget, presentation)
    }
    private fun requireExplicitTarget(caller: PluginInstanceId, id: UUID, digest: ByteArray?): ConfirmedPeerTarget = synchronized(gate) {
        if (closing) throw ServiceAccessException(PluginFailureCode.Unavailable)
        val target = require(caller, id)
        val captured = confirmedInvitations[id]
        if (if (digest == null) captured != null else captured == null || !MessageDigest.isEqual(captured, digest))
            throw ServiceAccessException(PluginFailureCode.Unauthorized)
        target
    }
    suspend fun createInvitation(caller: PluginInstanceId, localPeer: com.modi.connect.core.connectivity.PeerId,
        endpoints: List<ProtocolInvitationEndpoint>, mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm): OwnedInvitation =
        (pairing ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).create(caller, localPeer, endpoints, mode)
    private val listeners = mutableSetOf<TransportProviderId>()
    private val listenerFailures = ArrayDeque<PluginFailure>()
    fun getListenerFailures(): List<PluginFailure> = synchronized(gate) { listenerFailures.toList() }
    /** Explicit native listener authorization, never passive discovery. Transferred Sessions have independent owners. */
    suspend fun listen(caller: PluginInstanceId, provider: TransportProviderId, onSession: suspend (ProtocolSessionOwner) -> Unit) {
        currentCoroutineContext().ensureActive()
        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        sessions.requireAdmission(qr = true)
        val id = UUID.randomUUID()
        val call = synchronized(gate) {
            if (closing || resources == null || pending.size >= 128 || !listeners.add(provider)) throw ServiceAccessException(PluginFailureCode.Unavailable)
            try { resources!!.createChild().also { pending[id] = it } } catch (error: Throwable) { listeners.remove(provider); throw error }
        }
        try {
            val work = call.resources.launch {
                transports.accept(provider).collect { wire ->
                    var session: ProtocolSessionOwner? = null
                    var transferredToAdmission = false
                    try {
                        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                        val attempt = ExecutionGeneration.from(generation.incrementAndGet())
                        transferredToAdmission = true
                        session = sessions.admitConnection(wire, null, attempt, true)
                        currentCoroutineContext().ensureActive()
                        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                        onSession(session)
                    } catch (error: Throwable) {
                        withContext(NonCancellable) { if (session != null) session.close() else if (!transferredToAdmission) wire.close() }
                        currentCoroutineContext().ensureActive()
                        if (error is CoreSessionCleanupException || !isCurrentCaller(caller)) throw error
                        synchronized(gate) {
                            if (listenerFailures.size == 32) listenerFailures.removeFirst()
                            listenerFailures.addLast(PluginFailure(PluginFailureCode.Unauthorized, "identity-admission:${error.javaClass.simpleName}"))
                        }
                    }
                }
            }
            work.awaitCompletion()
        } finally {
            withContext(NonCancellable) { call.release() }
            synchronized(gate) { pending.remove(id); listeners.remove(provider) }
        }
    }
    override suspend fun release() {
        val calls = synchronized(gate) { closing = true; retainedTargets.clear(); connected.clear(); confirmedInvitations.clear(); pending.values.toList() }
        val errors = mutableListOf<Throwable>()
        for (call in calls) try { call.release() } catch (error: Throwable) { errors.add(error) }
        if (errors.isNotEmpty()) throw CoreSessionCleanupException(errors)
    }
}
