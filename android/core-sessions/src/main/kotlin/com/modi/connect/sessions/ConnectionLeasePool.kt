package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import com.modi.connect.core.transports.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import java.util.UUID

/** Core resource owner; usage capabilities never expose shared physical close or connection probing. */
class ConnectionLeasePool(private val sessions: SessionRegistry) {
    private val gate = Any()
    private val owners = mutableMapOf<ConnectionId, ConnectionOwner>()
    private var shutdown: Deferred<Unit>? = null

    suspend fun close() {
        val operation = synchronized(gate) {
            shutdown ?: run {
                val records = owners.values.toList(); val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        val failures = mutableListOf<Exception>()
                        supervisorScope {
                            val operations = records.map { owner -> async { owner.revoke(PluginFailure(PluginFailureCode.Unavailable, "Connection resource host stopped")) } }
                            for (operation in operations) {
                                try { operation.await() } catch (error: Exception) { failures.add(error) }
                            }
                        }
                        if (failures.isNotEmpty()) throw IllegalStateException("Connection pool cleanup incomplete").also { error -> failures.forEach(error::addSuppressed) }
                    } finally { root.complete() }
                }.also { shutdown = it }
            }
        }
        operation.start(); operation.await()
    }

    fun register(peer: PeerId, connection: ITransportConnection): ConnectionOwner {
        val id = connection.id; val descriptor = connection.descriptor
        check(PeerId.tryParse(peer.value) != null && id.value != UUID(0, 0) && connection.state == TransportConnectionState.Connected) {
            "Only a live, explicitly obtained transport may be registered"
        }
        return synchronized(gate) {
            check(shutdown == null && owners.size < 128 && id !in owners) { "Stopped pool, duplicate/unresolved connection or budget exceeded" }
            ConnectionOwner(this, peer, connection, id, descriptor).also { owners[id] = it }
        }
    }

    class ConnectionOwner internal constructor(private val pool: ConnectionLeasePool, private val peer: PeerId,
        private val wire: ITransportConnection, private val id: ConnectionId, private val descriptor: TransportProviderDescriptor) {
        private var phase = ConnectionOwnerPhase.Active
        private val active = mutableSetOf<Usage>()
        private val pending = mutableSetOf<Usage>()
        private val bindings = mutableMapOf<SessionRegistry.SessionHandle, SessionRegistry.ConnectionBinding>()
        private var close: Deferred<Unit>? = null
        private var scheduler: OpaqueFrameScheduler? = null
        private var schedulerClose: Deferred<Unit>? = null
        private var schedulerTotal = 0
        private var schedulerLaneBudget = 0
        private var revocation: PluginFailure? = null
        private var protocolUse: ProtocolByteUsage? = null
        private var protocolIssued = false

        /** Core composition only. Not a Channel/authorization grant; one sender per physical owner. */
        fun getOrCreateFrameScheduler(totalBudgetBytes: Int, perLaneBudgetBytes: Int): OpaqueFrameScheduler = synchronized(pool.gate) {
            check(pool.shutdown == null && phase == ConnectionOwnerPhase.Active && wire.state == TransportConnectionState.Connected && !protocolIssued) { "Connection resource owner unavailable" }
            scheduler?.let {
                check(schedulerTotal == totalBudgetBytes && schedulerLaneBudget == perLaneBudgetBytes) { "Shared connection scheduler policy conflict" }
                return@synchronized it
            }
            OpaqueFrameScheduler(wire, totalBudgetBytes, perLaneBudgetBytes).also {
                scheduler = it; schedulerTotal = totalBudgetBytes; schedulerLaneBudget = perLaneBudgetBytes
            }
        }

        /** Native protocol owner only. One reader/serialized writer per physical connection, not a business Channel. */
        suspend fun acquireProtocolUsage(resources: IResourceScope, session: SessionRegistry.SessionHandle, owner: PluginInstanceId): IProtocolConnectionUsage {
            val use = synchronized(pool.gate) {
                val snapshot = session.getSnapshot()
                check(pool.shutdown == null && phase == ConnectionOwnerPhase.Active && wire.state == TransportConnectionState.Connected &&
                    pool.sessions.owns(session) && pool.owners[id] === this && snapshot.remotePeer == peer &&
                    snapshot.phase in listOf(PeerSessionPhase.Created, PeerSessionPhase.TransportBound) && owner.value != UUID(0, 0) &&
                    !protocolIssued && scheduler == null) { "Unavailable or already assigned protocol byte owner" }
                val binding = bindings[session] ?: session.bindConnection(peer, id, descriptor.id).also { bindings[session] = it }
                lateinit var value: ProtocolByteUsage
                value = ProtocolByteUsage(owner, ProtocolSessionBinding(snapshot.localPeer, snapshot.remotePeer, snapshot.id, id, binding.snapshot.bindingGeneration),
                    descriptor, wire, {
                        synchronized(pool.gate) { protocolUse === value && phase == ConnectionOwnerPhase.Active &&
                            wire.state == TransportConnectionState.Connected && pool.sessions.owns(session) && session.getSnapshot().phase == PeerSessionPhase.TransportBound }
                    }, { startProtocolRelease(it, session).await() })
                protocolUse = value; protocolIssued = true; value
            }
            try { resources.defer { use.release() }; return use }
            catch (registration: Exception) {
                withContext(NonCancellable) { try { use.release() } catch (cleanup: Exception) { registration.addSuppressed(cleanup) } }
                throw registration
            }
        }
        private fun startProtocolRelease(use: ProtocolByteUsage, session: SessionRegistry.SessionHandle): Deferred<Unit> = synchronized(pool.gate) {
            use.markClosing()
            use.releaseOperation ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        use.cancelIo()
                        var cleanup = synchronized(pool.gate) { close ?: if (active.isEmpty()) beginClose() else null }
                        cleanup?.await() // Native close may be required to unblock the last reader.
                        use.drain()
                        cleanup = synchronized(pool.gate) {
                            if (protocolUse === use) {
                                protocolUse = null
                                if (active.none { it.session === session }) bindings.remove(session)?.let(session::unbindConnection)
                            }
                            close ?: if (active.isEmpty()) beginClose() else null
                        }
                        cleanup?.await(); Unit
                    } finally { root.complete() }
                }.also { use.releaseOperation = it; it.start() }
            }
        }

        suspend fun acquire(resources: IResourceScope, session: SessionRegistry.SessionHandle, owner: PluginInstanceId,
            request: BusinessInstanceRequest, purpose: CapabilityId): IConnectionUsageLease {
            val use = acquireCore(session, owner, request, purpose)
            try { resources.defer { use.release() }; return use }
            catch (registration: Exception) {
                // Cancellation of the caller must not abandon a usage that failed scope registration.
                withContext(NonCancellable) {
                    try { use.release() } catch (cleanup: Exception) { registration.addSuppressed(cleanup) }
                }
                throw registration
            }
        }
        private fun acquireCore(session: SessionRegistry.SessionHandle, owner: PluginInstanceId,
            request: BusinessInstanceRequest, purpose: CapabilityId): IConnectionUsageLease = synchronized(pool.gate) {
            val snapshot = session.getSnapshot()
            check(pool.shutdown == null && phase == ConnectionOwnerPhase.Active && wire.state == TransportConnectionState.Connected && pool.sessions.owns(session) &&
                pool.owners[id] === this && snapshot.remotePeer == peer && snapshot.phase in listOf(PeerSessionPhase.Created, PeerSessionPhase.TransportBound) &&
                owner.value != UUID(0, 0) && request.id.value != UUID(0, 0) && request.generation.value > 0 &&
                (request.scope as? BusinessScope.PeerScope)?.peerId == peer && CapabilityId.tryParse(purpose.value) != null) {
                "Unavailable connection or mismatched owner/session scope"
            }
            check(active.size < 256) { "Connection usage budget exceeded" }
            if (session !in bindings) bindings[session] = session.bindConnection(peer, id, descriptor.id)
            Usage(session, owner, request, purpose).also { active.add(it) }
        }
        suspend fun revoke(reason: PluginFailure) {
            val operation = synchronized(pool.gate) {
                if (revocation == null) revocation = reason
                (active + pending).forEach { it.phase = ConnectionUsePhase.Revoked; it.failure = revocation; pending.add(it) }
                active.clear(); beginClose()
            }
            operation.start(); operation.await()
        }
        private fun beginClose(): Deferred<Unit> {
            close?.let { return it }
            phase = ConnectionOwnerPhase.Closing
            schedulerClose = scheduler?.beginClose()
            val root = SupervisorJob()
            return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                try { closeCore() } finally { root.complete() }
            }.also { close = it; it.start() }
        }
        private suspend fun closeCore() {
            try {
                val protocol = synchronized(pool.gate) { protocolUse?.also { it.markClosing() } }
                protocol?.cancelIo()
                wire.close()
                protocol?.drain()
                schedulerClose?.await()
                check(wire.state == TransportConnectionState.Closed) { "Transport did not confirm Closed after cleanup" }
                synchronized(pool.gate) {
                    bindings.forEach { (session, binding) -> session.unbindConnection(binding) }
                    bindings.clear(); phase = ConnectionOwnerPhase.Closed; protocolUse = null
                    pending.forEach { it.phase = if (it.failure == null) ConnectionUsePhase.Released else ConnectionUsePhase.Revoked }
                    pending.clear()
                    if (pool.owners[id] === this) pool.owners.remove(id)
                }
            } catch (error: Exception) {
                synchronized(pool.gate) {
                    phase = ConnectionOwnerPhase.CloseFailed
                    val failure = PluginFailure(PluginFailureCode.CleanupIncomplete, "Transport close did not converge")
                    pending.forEach { it.phase = ConnectionUsePhase.ReleaseFailed; it.cleanupFailure = failure }
                }
                throw error
            }
        }
        private fun startRelease(use: Usage): Deferred<ConnectionUseSnapshot> = synchronized(pool.gate) {
            use.releaseOperation?.let { return@synchronized it }
            if (use.phase == ConnectionUsePhase.Active) {
                active.remove(use)
                if (active.isNotEmpty() || protocolUse?.isClosing == false) {
                    if (active.none { it.session === use.session } && protocolUse?.binding?.sessionId != use.session.getSnapshot().id)
                        bindings.remove(use.session)?.let(use.session::unbindConnection)
                    use.phase = ConnectionUsePhase.Released
                    return@synchronized CompletableDeferred(snapshot(use)).also { use.releaseOperation = it }
                }
                use.phase = ConnectionUsePhase.Releasing; pending.add(use); beginClose()
            }
            val cleanup = close
            val root = SupervisorJob()
            CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                try { cleanup?.await(); synchronized(pool.gate) { snapshot(use) } } finally { root.complete() }
            }.also { use.releaseOperation = it; it.start() }
        }
        private fun snapshot(use: Usage) = ConnectionUseSnapshot(id, use.session.getSnapshot().id, use.owner, use.request.id,
            use.request.generation, use.purpose, use.phase, phase, use.failure, use.cleanupFailure)

        private inner class Usage(val session: SessionRegistry.SessionHandle, val owner: PluginInstanceId,
            val request: BusinessInstanceRequest, val purpose: CapabilityId) : IConnectionUsageLease {
            var phase = ConnectionUsePhase.Active
            var failure: PluginFailure? = null
            var cleanupFailure: PluginFailure? = null
            var releaseOperation: Deferred<ConnectionUseSnapshot>? = null
            override fun getSnapshot(): ConnectionUseSnapshot = synchronized(pool.gate) { snapshot(this) }
            override suspend fun release(): ConnectionUseSnapshot = startRelease(this).await()
        }
    }
}
