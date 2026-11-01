package com.modi.connect.sessions

import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.util.UUID
import java.util.concurrent.atomic.AtomicLong

/** Native-only dispatch. Claims/endpoints are not authenticated identity; passive discovery never calls connect. */
class ConfirmedConnectionDispatcher(private val peers: IPeerDirectory, private val transports: TransportRuntime,
    private val pool: ConnectionLeasePool, private val sessions: SessionDirectoryPlugin, private val protocol: IProtocolControl,
    private val isCurrentCaller: (PluginInstanceId) -> Boolean) : IPlugin {
    private val gate = Any(); private val pending = mutableMapOf<UUID, IChildResourceScope>()
    private var resources: IResourceScope? = null; private var closing = false; private val generation = AtomicLong()
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.connections"), "modi.core", "0.1.0", "^0.1.12",
            roles = listOf(PluginRole.CoreService), packageDependencies = listOf("core.sessions", "core.transports").map { PackageDependency(PluginId.parse(it), "*") })
    }
    override suspend fun initialize(context: IPluginContext) { currentCoroutineContext().ensureActive(); resources = context.resources; context.resources.defer { release() } }
    private fun require(caller: PluginInstanceId, id: UUID): ConfirmedPeerTarget {
        if (!isCurrentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val target = peers.getSnapshot().targets.singleOrNull { it.confirmationId == id && it.ownerId == caller && it.availability == TargetAvailability.Available }
        if (target?.expectedPeer == null) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        return target
    }
    suspend fun connect(caller: PluginInstanceId, confirmation: UUID): ProtocolSessionOwner {
        currentCoroutineContext().ensureActive(); val target = require(caller, confirmation); val expectedPeer = checkNotNull(target.expectedPeer); val status = protocol.getSnapshot()
        if (status.failure != null || status.supportedFeatures.none { it.capabilityId.value == "protocol.sessions" })
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION")
        val call = synchronized(gate) {
            if (closing || resources == null || pending.size >= 128 || confirmation in pending) throw ServiceAccessException(PluginFailureCode.Unavailable)
            resources!!.createChild().also { pending[confirmation] = it }
        }
        var result: ProtocolSessionOwner? = null; var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                var wire: ITransportConnection? = null; var registered: ConnectionLeasePool.ConnectionOwner? = null; var opened: ProtocolSessionOwner? = null
                try {
                    if (require(caller, confirmation) != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    wire = transports.connect(target.provider, TransportConnectRequest(expectedPeer, target.endpoint,
                        ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(generation.incrementAndGet())))
                    currentCoroutineContext().ensureActive()
                    if (require(caller, confirmation) != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
                    registered = pool.register(expectedPeer, wire)
                    opened = sessions.openRegisteredConnection(registered, expectedPeer)
                    currentCoroutineContext().ensureActive()
                    if (require(caller, confirmation) != target) throw ServiceAccessException(PluginFailureCode.Unauthorized)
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
            return checkNotNull(result)
        } catch (error: Throwable) {
            withContext(NonCancellable) { call.release() }
            synchronized(gate) { pending.remove(confirmation) }
            throw error
        }
    }
    override suspend fun release() {
        val calls = synchronized(gate) { closing = true; pending.values.toList() }
        val errors = mutableListOf<Throwable>()
        for (call in calls) try { call.release() } catch (error: Throwable) { errors.add(error) }
        if (errors.isNotEmpty()) throw CoreSessionCleanupException(errors)
    }
}
