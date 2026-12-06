package com.modi.connect.platform.runtime

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import java.util.UUID

/** Trusted native SDK bridge; generic provider/endpoint values, no enum or wire assumptions. */
internal class PeerConnectionsPlugin(private val product: () -> NextCoreProductComposition) : IPlugin, IPeerConnectionCommands, IPairingAdmissionCommands {
    companion object {
        val declaration = PluginManifest(PluginId.parse("core.client-connections"), "modi.core", "0.1.0", "^0.1.24", roles = listOf(PluginRole.CoreService),
            packageDependencies = listOf("core.connections", "core.peers").map { PackageDependency(PluginId.parse(it), "*") })
    }
    private val gate = Any(); private val calls = mutableSetOf<IChildResourceScope>(); private val invitations = mutableSetOf<Invitation>()
    private var fallbackMode = ProtocolAuthorizationMode.LongTerm
    private var resources: IResourceScope? = null; private var caller: PluginInstanceId? = null; private var closing = false

    fun createBorrowedPairingAdmission(): IPairingAdmissionCommands = BorrowedPairingView(this)

    override suspend fun initialize(context: IPluginContext) { resources = context.resources; caller = context.instanceId; context.resources.defer { release() } }
    private fun requireOwner(): PluginInstanceId = synchronized(gate) {
        caller?.takeIf { !closing && resources != null && product().host.isCurrentPlugin(it) } ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
    }
    override fun getPeers(): PeerDirectorySnapshot { requireOwner(); return product().peers.getSnapshot() }
    override fun getProviders(): List<com.modi.connect.core.transports.TransportProviderDescriptor> { requireOwner(); return product().transports.getProviders() }
    override fun getSessions(): List<ProtocolSessionSnapshot> { requireOwner(); return product().sessionControl.getProtocolSessions() }

    override fun getSnapshot(): PairingAdmissionSnapshot {
        requireOwner()
        val core = product()
        val sessionProjections = core.sessionControl.getActiveSessionOwners().map { owner ->
            val snap = owner.getSnapshot()
            SessionAuthorizationProjectionSnapshot(
                sessionId = snap.binding.sessionId,
                peerId = snap.binding.expectedPeer,
                phase = snap.phase,
                authorizationMode = owner.getAuthorizationMode(),
                temporaryDeadlineMonotonicUs = owner.getTemporaryDeadlineMonotonicUs(),
                activePaths = snap.activePaths,
            )
        }
        val authority = core.admissionAuthority
        if (authority != null) return authority.captureSnapshot(sessionProjections)
        return synchronized(gate) {
            PairingAdmissionSnapshot(fallbackMode, emptyList(), emptyList(), emptyList(), sessionProjections)
        }
    }

    override fun setSelectedMode(mode: ProtocolAuthorizationMode) {
        requireOwner()
        val authority = product().admissionAuthority
        if (authority != null) authority.setSelectedMode(mode)
        else synchronized(gate) { fallbackMode = mode }
    }

    private suspend fun <T> owned(body: suspend (PluginInstanceId) -> T): T {
        val identity = requireOwner(); currentCoroutineContext().ensureActive()
        val child = synchronized(gate) { if (closing || calls.size >= 128) throw ServiceAccessException(PluginFailureCode.Unavailable); resources!!.createChild().also(calls::add) }
        val result = CompletableDeferred<T>()
        try {
            val work = child.resources.launch { try { requireOwner(); result.complete(body(identity)) } catch (error: Throwable) { result.completeExceptionally(error) } }
            try { work.awaitCompletion(); return result.await() }
            catch (cancelled: CancellationException) { work.requestCancel(); throw cancelled }
        } finally { withContext(NonCancellable) { child.release() }; synchronized(gate) { calls.remove(child) } }
    }
    override suspend fun closeIdleSession(session: SessionId): Boolean = owned { product().sessionControl.closeIdleSession(session) }
    override suspend fun readInvitation(presentation: String) = owned { product().connectionControl.readInvitation(it, presentation) }
    override suspend fun connectObservation(observation: UUID) = owned { owner ->
        val core = product(); val confirmation = core.peers.confirmTarget(owner, observation)
        try {
            val session = core.connectionControl.connect(owner, confirmation)
            session.getLongTermPeer()?.let { core.peers.rememberPeer(it, null) }
            session.getSnapshot()
        }
        finally { core.peers.clearTarget(owner, confirmation) }
    }
    override suspend fun connectSasObservation(observation: UUID, mode: ProtocolAuthorizationMode) = owned { owner ->
        val core = product(); val confirmation = core.peers.confirmTarget(owner, observation)
        try {
            val session = core.connectionControl.connectSas(owner, confirmation, mode)
            session.getLongTermPeer()?.let { core.peers.rememberPeer(it, null) }
            session.getSnapshot()
        }
        finally { core.peers.clearTarget(owner, confirmation) }
    }
    override suspend fun confirmSas(promptId: UUID): Boolean = owned {
        val authority = product().admissionAuthority
            ?: throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
        authority.respondSas(promptId, accept = true)
    }
    override suspend fun rejectSas(promptId: UUID): Boolean = owned {
        val authority = product().admissionAuthority
            ?: throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
        authority.respondSas(promptId, accept = false)
    }
    override fun provisionPakeVerifier(parameters: ByteArray, verifierRecord: PakeVerifierSecret) {
        requireOwner()
        val authority = product().admissionAuthority
            ?: throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
        authority.provisionPakeVerifier(parameters, verifierRecord)
    }
    override fun openPakeWindow(
        registrationId: String,
        allowedMode: ProtocolAuthorizationMode,
        durationSeconds: Int,
        maxAttempts: Int,
    ): PakeVerificationWindowSnapshot {
        requireOwner()
        val authority = product().admissionAuthority
            ?: throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
        return authority.openPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts)
    }
    override suspend fun connectPakeObservation(
        observation: UUID,
        parameters: ByteArray,
        code: PakeSecretCode,
        mode: ProtocolAuthorizationMode,
    ): ProtocolSessionSnapshot = owned { owner ->
        val core = product(); val confirmation = core.peers.confirmTarget(owner, observation)
        try {
            val session = core.connectionControl.connectPake(owner, confirmation, parameters, code, mode)
            session.getLongTermPeer()?.let { core.peers.rememberPeer(it, null) }
            session.getSnapshot()
        }
        finally { core.peers.clearTarget(owner, confirmation) }
    }
    override suspend fun attachSessionPath(session: SessionId, observation: UUID): ProtocolVerifiedPathSnapshot = owned { owner ->
        val core = product(); val confirmation = core.peers.confirmTarget(owner, observation)
        try {
            core.connectionControl.attachSessionPath(owner, session, confirmation)
        }
        finally { core.peers.clearTarget(owner, confirmation) }
    }
    override suspend fun acceptSessionPath(session: SessionId, provider: TransportProviderId): ProtocolVerifiedPathSnapshot = owned { owner ->
        product().connectionControl.acceptSessionPath(owner, session, provider)
    }
    override suspend fun detachSessionPath(session: SessionId, connectionId: ConnectionId): Boolean = owned { owner ->
        product().connectionControl.detachSessionPath(owner, session, connectionId)
    }
    override suspend fun disconnectSession(session: SessionId): Boolean = owned {
        val core = product()
        val owner = core.sessionControl.getActiveSessionOwners()
            .firstOrNull { it.getSnapshot().binding.sessionId == session }
        owner?.getSnapshot()?.binding?.expectedPeer?.let { core.admissionAuthority?.revokeTemporaryPeer(it) }
        core.sessionControl.closeSession(session)
    }
    override suspend fun connectInvitation(presentation: String, selected: ProtocolInvitationEndpoint) = owned { owner ->
        val core = product(); val confirmation = core.connectionControl.confirmInvitation(owner, presentation, selected)
        try {
            val session = core.connectionControl.connectInvitation(owner, confirmation, presentation)
            session.getLongTermPeer()?.let { core.peers.rememberPeer(it, null) }
            session.getSnapshot()
        }
        finally { core.peers.clearTarget(owner, confirmation) }
    }
    override suspend fun createInvitation(providers: List<TransportProviderId>): IPeerInvitationLease =
        createInvitationWithMode(providers, ProtocolAuthorizationMode.LongTerm)

    override suspend fun createInvitationWithMode(providers: List<TransportProviderId>, mode: ProtocolAuthorizationMode): IPeerInvitationLease = owned { owner ->
        val core = product(); val invitation = core.connectionControl.prepareInvitation(owner, core.localPeer, providers, mode)
        try {
            val lease = Invitation(invitation) { synchronized(gate) { invitations.remove(it) }; Unit }
            synchronized(gate) { if (closing || invitations.size >= 32) throw ServiceAccessException(PluginFailureCode.Unavailable); invitations.add(lease) }
            lease
        } catch (error: Throwable) { withContext(NonCancellable) { invitation.release() }; throw error }
    }
    override suspend fun listen(provider: TransportProviderId) { owned { owner ->
        product().connectionControl.listen(owner, provider) { session ->
            session.getLongTermPeer()?.let { product().peers.rememberPeer(it, null) }
        }
        Unit
    } }
    override suspend fun forgetPeer(peer: PeerId) { owned {
        val core = product()
        core.admissionAuthority?.revokeTemporaryPeer(peer)
        core.peers.revokePeer(peer)
    } }
    override suspend fun release() {
        val current = synchronized(gate) { closing = true; calls.toList() }; val errors = mutableListOf<Throwable>()
        current.forEach { try { it.release() } catch (error: Throwable) { errors.add(error) } }
        val issued = synchronized(gate) { invitations.toList() }
        issued.forEach { try { it.close() } catch (error: Throwable) { errors.add(error) } }
        if (errors.isNotEmpty()) throw IllegalStateException("Peer command cleanup incomplete", errors.first()).apply { errors.drop(1).forEach(::addSuppressed) }
    }
    private class Invitation(private val invitation: com.modi.connect.sessions.OwnedInvitation, private val closed: (Invitation) -> Unit) : IPeerInvitationLease {
        private val gate = Any(); private var stopping: Deferred<Unit>? = null
        override val document get() = invitation.document
        override suspend fun close() {
            val task = synchronized(gate) { stopping ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { invitation.release(); closed(this@Invitation) } finally { root.complete() } }.also { stopping = it }
            } }
            task.start(); task.await()
        }
    }
    private class BorrowedPairingView(private val owner: PeerConnectionsPlugin) : IPairingAdmissionCommands {
        override fun getSnapshot(): PairingAdmissionSnapshot = owner.getSnapshot()
        override fun setSelectedMode(mode: ProtocolAuthorizationMode) = owner.setSelectedMode(mode)
        override suspend fun createInvitationWithMode(providers: List<TransportProviderId>, mode: ProtocolAuthorizationMode): IPeerInvitationLease =
            owner.createInvitationWithMode(providers, mode)
        override suspend fun connectSasObservation(observation: UUID, mode: ProtocolAuthorizationMode): ProtocolSessionSnapshot =
            owner.connectSasObservation(observation, mode)
        override suspend fun confirmSas(promptId: UUID): Boolean = owner.confirmSas(promptId)
        override suspend fun rejectSas(promptId: UUID): Boolean = owner.rejectSas(promptId)
        override fun provisionPakeVerifier(parameters: ByteArray, verifierRecord: PakeVerifierSecret) =
            owner.provisionPakeVerifier(parameters, verifierRecord)
        override fun openPakeWindow(registrationId: String, allowedMode: ProtocolAuthorizationMode, durationSeconds: Int, maxAttempts: Int): PakeVerificationWindowSnapshot =
            owner.openPakeWindow(registrationId, allowedMode, durationSeconds, maxAttempts)
        override suspend fun connectPakeObservation(observation: UUID, parameters: ByteArray, code: PakeSecretCode, mode: ProtocolAuthorizationMode): ProtocolSessionSnapshot =
            owner.connectPakeObservation(observation, parameters, code, mode)
        override suspend fun attachSessionPath(session: SessionId, observation: UUID): ProtocolVerifiedPathSnapshot =
            owner.attachSessionPath(session, observation)
        override suspend fun acceptSessionPath(session: SessionId, provider: TransportProviderId): ProtocolVerifiedPathSnapshot =
            owner.acceptSessionPath(session, provider)
        override suspend fun detachSessionPath(session: SessionId, connectionId: ConnectionId): Boolean =
            owner.detachSessionPath(session, connectionId)
        override suspend fun disconnectSession(session: SessionId): Boolean =
            owner.disconnectSession(session)
    }
}
