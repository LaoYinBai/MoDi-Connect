package com.modi.connect.sessions

import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*

/** Core composition exports caller-scoped activity, never physical transport or session mutation authority. */
class SessionDirectoryPlugin(private val sessions: SessionRegistry, private val connections: ConnectionLeasePool,
    private val protocol: IProtocolControl? = null, private val protocolOwner: (() -> PluginInstanceId)? = null,
    private val revokeCompanions: suspend (ProtocolSessionBinding) -> Unit = { },
    private val sessionAuthenticated: (suspend (ProtocolSessionOwner, IResourceScope) -> Unit)? = null) : IPlugin, IServicePlugin {
    private val gate = Any()
    private var stop: Deferred<Unit>? = null
    private var lifecycle: CoreSessionLifecycle? = null
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.sessions"), "modi.core", "0.1.0", "^0.1.12",
            roles = listOf(PluginRole.CoreService), providedServices = listOf("session.directory", "session.updates").map { ProvidedService(CapabilityId.parse(it), "0.1.0") })
    }
    override suspend fun initialize(context: IPluginContext) {
        require((protocol == null) == (protocolOwner == null)) { "Incomplete native protocol composition" }
        context.resources.defer { stop() }
        if (protocol != null) lifecycle = CoreSessionLifecycle(sessions, protocol, protocolOwner!!, revokeCompanions, context, sessionAuthenticated)
    }
    /** Native confirmed-target/listener dispatch only, never exported by the read-only service. */
    suspend fun openRegisteredConnection(connection: ConnectionLeasePool.ConnectionOwner, peer: PeerId): ProtocolSessionOwner =
        (lifecycle ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).open(connection, peer)
    val localPeer get() = sessions.localPeer
    fun requireAdmission(qr: Boolean = false): IProtocolAdmissionControl = requireAdmission(protocol, qr)
    suspend fun admitConnection(wire: com.modi.connect.core.transports.ITransportConnection, expectedPeer: PeerId?, generation: ExecutionGeneration, incoming: Boolean): ProtocolSessionOwner =
        admitConnection(localPeer, protocol, connections, lifecycle, wire, expectedPeer, generation, incoming)

    internal suspend fun admitConnection(
        wire: com.modi.connect.core.transports.ITransportConnection,
        expectedPeer: PeerId?,
        generation: ExecutionGeneration,
        incoming: Boolean,
        invitationPresentation: String?,
        sasMode: ProtocolAuthorizationMode? = null,
        pakeMode: ProtocolAuthorizationMode? = null,
        pakeParameters: ByteArray? = null,
        pakeSecret: com.modi.connect.core.peers.PakeSecretCode? = null,
    ): ProtocolSessionOwner =
        admitConnection(
            localPeer, protocol, connections, lifecycle, wire, expectedPeer, generation, incoming,
            invitationPresentation, sasMode, pakeMode, pakeParameters, pakeSecret,
        )
    /** Native admitted-business broker only. IDs by themselves never grant authentication. */
    fun findAuthenticatedSession(id: com.modi.connect.core.connectivity.SessionId): ProtocolSessionOwner =
        (lifecycle ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).findAuthenticated(id)
    fun getActiveSessionOwners(): List<ProtocolSessionOwner> = lifecycle?.getSessionOwners().orEmpty()
    suspend fun closeIdleSession(id: com.modi.connect.core.connectivity.SessionId): Boolean =
        (lifecycle ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).closeIdle(id)
    suspend fun closeSession(id: com.modi.connect.core.connectivity.SessionId): Boolean =
        (lifecycle ?: throw ServiceAccessException(PluginFailureCode.Unavailable)).closeSession(id)
    fun getProtocolSessions(): List<ProtocolSessionSnapshot> = lifecycle?.getSnapshots().orEmpty()
    suspend fun reapClosedSessions() { lifecycle?.reap() }
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("session.directory"), ISessionDirectory::class.java) { sessions.createView(it.instanceId) }
        publisher.publish(CapabilityId.parse("session.updates"), ISessionUpdates::class.java) {
            sessions.createUpdatesView(it.instanceId, (it as? IServiceBindingContext ?: throw ServiceAccessException(PluginFailureCode.Incompatible)).resources)
        }
    }
    override suspend fun release() { stop() }
    private suspend fun stop() {
        val operation = synchronized(gate) {
            stop ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        val failures = mutableListOf<Throwable>()
                        lifecycle?.let { try { it.stop() } catch (error: Exception) { failures.add(error) } }
                        sessions.requestStop()
                        try { connections.close() } catch (error: Exception) { failures.add(error) }
                        try { sessions.completeStop() } catch (error: Exception) { failures.add(error) }
                        if (failures.isNotEmpty()) throw CoreSessionCleanupException(failures)
                    } finally { root.complete() }
                }.also { stop = it }
            }
        }
        operation.start(); operation.await()
    }
}
