package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.SessionId
import com.modi.connect.core.plugins.PluginInstanceId
import com.modi.connect.core.protocols.IProtocolAdmissionLease
import com.modi.connect.core.protocols.IProtocolAdmissionUsage
import com.modi.connect.core.protocols.IProtocolConnectionUsage
import com.modi.connect.core.protocols.IProtocolSessionLease
import com.modi.connect.core.protocols.ProtocolSessionBinding
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.util.UUID

/** Transfers a verified provisional owner through the existing NextCore binding port. */
internal class ProtocolAdmissionHandoff(
    private val provisional: IProtocolAdmissionUsage,
    private val owner: PluginInstanceId,
    override val verifiedPeer: PeerId,
    private val evidenceCurrent: () -> Boolean,
    private val bind: suspend (IProtocolConnectionUsage) -> IProtocolSessionLease,
    private val closeProvisional: suspend () -> Unit,
) : IProtocolAdmissionLease {
    companion object {
        fun fromNative(
            provisional: IProtocolAdmissionUsage,
            owner: PluginInstanceId,
            state: ProtocolHostSessionState,
            bind: suspend (IProtocolConnectionUsage) -> IProtocolSessionLease,
            close: suspend () -> Unit,
        ): ProtocolAdmissionHandoff {
            val peer = checkNotNull(state.verifiedPeer()) { "Native admission has no current verified peer" }
            return ProtocolAdmissionHandoff(provisional, owner, peer, { state.verifiedPeer() == peer }, bind, close)
        }
    }
    override val binding = provisional.binding
    private val lifecycle = Mutex()
    @Volatile private var transferred = false
    @Volatile private var closing = false
    private var cleanup: CompletableDeferred<Unit>? = null
    override val isCurrent get() = !closing && !transferred && evidenceCurrent()

    init {
        require(PeerId.tryParse(verifiedPeer.value) != null && verifiedPeer != binding.localPeer &&
            (binding.expectedPeer == null || verifiedPeer == binding.expectedPeer) && owner.value != UUID(0, 0))
    }

    override suspend fun bindSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease =
        lifecycle.withLock {
            check(isCurrent && !provisional.isActive && usage.isActive && usage.ownerId == owner &&
                binding == usage.binding && binding.connectionId == this.binding.connectionId &&
                binding.localPeer == this.binding.localPeer && binding.expectedPeer == verifiedPeer &&
                SessionId.tryParse(binding.sessionId.value) != null && binding.connectionGeneration.value > 0 &&
                usage.descriptor == provisional.descriptor) { "Session does not own the verified physical usage" }
            currentCoroutineContext().ensureActive()
            bind(usage).also { transferred = true }
        }

    override suspend fun close() = withContext(NonCancellable) {
        val (result, started) = lifecycle.withLock {
            if (transferred) return@withContext
            closing = true
            cleanup?.let { it to false } ?: (CompletableDeferred<Unit>().also { cleanup = it } to true)
        }
        if (started) {
            try { closeProvisional(); result.complete(Unit) }
            catch (failure: Throwable) { result.completeExceptionally(failure) }
        }
        result.await()
    }
}
