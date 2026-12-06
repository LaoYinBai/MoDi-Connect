package com.modi.connect.sessions

import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Arrays
import java.util.concurrent.atomic.AtomicBoolean

/** Provisional single reader/serialized writer. Never allocates fake topology or closes the physical wire. */
internal class ProtocolAdmissionUsage(
    private val wire: ITransportConnection,
    override val binding: ProtocolAdmissionBinding,
    private var invitationPresentation: String? = null,
    private var sasMode: ProtocolAuthorizationMode? = null,
    private var pakeMode: ProtocolAuthorizationMode? = null,
    pakeParameters: ByteArray? = null,
    pakeSecret: ByteArray? = null,
) : IProtocolInvitationAdmissionUsage, IProtocolSasAdmissionUsage, IProtocolPakeAdmissionUsage {
    private val gate = Any()
    private val lifetime = Job()
    private val writer = Mutex()
    private val reader = AtomicBoolean()
    private var stopped = false
    private var inflight = 0
    private var drained = CompletableDeferred(Unit)
    private var storedPakeParameters: ByteArray? = pakeParameters?.copyOf()
    private var storedPakeSecret: ByteArray? = pakeSecret?.copyOf()

    override val descriptor get() = wire.descriptor
    override val isActive get() = synchronized(gate) { !stopped && wire.state == TransportConnectionState.Connected }

    override fun getInvitationPresentation(): String? = synchronized(gate) { invitationPresentation.takeIf { isActive } }
    override fun getSasAuthorizationMode(): ProtocolAuthorizationMode? = synchronized(gate) { sasMode.takeIf { isActive } }
    override fun getPakeAuthorizationMode(): ProtocolAuthorizationMode? = synchronized(gate) { pakeMode.takeIf { isActive } }
    override fun getPakeParameters(): ByteArray? = synchronized(gate) {
        if (isActive) storedPakeParameters?.copyOf() else null
    }

    override fun usePakeSecret(operation: (ByteArray) -> Boolean): Boolean = synchronized(gate) {
        val secret = storedPakeSecret
        if (!isActive || secret == null) false
        else {
            val copy = secret.copyOf()
            try { operation(copy) }
            finally { Arrays.fill(copy, 0.toByte()) }
        }
    }

    private fun enter() = synchronized(gate) {
        check(isActive) { "Provisional I/O ended" }
        if (inflight++ == 0) drained = CompletableDeferred()
    }

    private fun exit() = synchronized(gate) {
        if (--inflight == 0) drained.complete(Unit)
        Unit
    }

    private suspend fun <T> owned(body: suspend () -> T): T = coroutineScope {
        val handle = lifetime.invokeOnCompletion { cancel(CancellationException("Admission I/O ended")) }
        try { ensureActive(); body() } finally { handle.dispose() }
    }

    override suspend fun send(bytes: ByteArray): TransportSendReceipt {
        enter()
        try { return owned { writer.withLock { currentCoroutineContext().ensureActive(); wire.send(bytes) } } }
        finally { exit() }
    }

    override fun receive(): Flow<ByteArray> = flow {
        enter()
        var acquired = false
        try {
            check(reader.compareAndSet(false, true)) { "Provisional reader already owned" }
            acquired = true
            owned { wire.receive().collect { currentCoroutineContext().ensureActive(); emit(it) } }
        } finally {
            if (acquired) reader.set(false)
            exit()
        }
    }

    suspend fun quiesce() {
        val drain = synchronized(gate) {
            stopped = true
            invitationPresentation = null
            sasMode = null
            pakeMode = null
            storedPakeParameters = null
            storedPakeSecret?.let { Arrays.fill(it, 0.toByte()) }
            storedPakeSecret = null
            drained
        }
        lifetime.cancel()
        drain.await()
    }
}
