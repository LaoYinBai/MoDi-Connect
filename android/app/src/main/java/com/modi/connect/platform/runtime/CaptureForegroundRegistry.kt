package com.modi.connect.platform.runtime

import com.modi.connect.core.plugins.BusinessInstanceRequest
import kotlinx.coroutines.*
import java.util.UUID

/** Process-local OS callback bridge, outside Kernel. Entries are exact native intent usages, not plugin
 * registration or permission grants. One Android service may be shared; releasing A cannot stop B. */
internal object CaptureForegroundRegistry {
    const val MICROPHONE = 1
    const val PROJECTION = 2
    interface Host {
        val destroyed: Deferred<Unit>
        fun applyTypes(mask: Int)
        fun finish()
        suspend fun refresh() // Native implementation marshals to its main dispatcher.
    }
    private val gate = Any()
    private val entries = mutableMapOf<UUID, Lease>()
    private var stopping: Host? = null
    fun register(request: BusinessInstanceRequest, mask: Int, stillCurrent: () -> Boolean,
        lost: () -> Unit): Lease = synchronized(gate) {
        require(mask in 1..3)
        check(stopping == null && entries.size < 128) { "Foreground service cleanup pending or budget exceeded" }
        Lease(UUID.randomUUID(), request, mask, stillCurrent, lost).also { entries[it.id] = it }
    }
    class Lease internal constructor(val id: UUID, val request: BusinessInstanceRequest, internal val mask: Int,
        internal val current: () -> Boolean, internal val lost: () -> Unit) {
        private val observed = CompletableDeferred<Host?>()
        private val ready = CompletableDeferred<Host>()
        internal var host: Host? = null
        internal var closing = false
        private var issued = false
        internal fun issuedState(): Boolean = issued // Registry gate held by caller.
        private var cleanup: Deferred<Unit>? = null
        @Volatile var callbackFailure: String? = null
            private set
        /** Caller must serialize this synchronous admission with its native intent's Stop. */
        fun launch(start: (UUID) -> Unit) {
            synchronized(gate) {
                check(!closing && !issued && entries[id] === this) { "Foreground request revoked" }
                issued = true
                try { start(id) } catch (failure: Throwable) {
                    issued = false; entries.remove(id); observed.complete(null); ready.completeExceptionally(failure); throw failure
                }
            }
        }
        suspend fun awaitReady(): Host = ready.await()
        internal fun started(value: Host) { observed.complete(value) }
        internal fun completeReady(value: Host) { ready.complete(value) }
        internal fun fail(error: Throwable) { ready.completeExceptionally(error) }
        internal fun notifyLost() { try { lost() } catch (failure: Throwable) { callbackFailure = failure.javaClass.simpleName } }
        suspend fun close() {
            val task = synchronized(gate) {
                closing = true
                cleanup ?: run {
                    val root = SupervisorJob()
                    CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                        try {
                            val active = if (issued) observed.await() else null
                            synchronized(gate) { if (entries[id] === this@Lease) entries.remove(id) }
                            if (active != null && !active.destroyed.isCompleted) {
                                active.refresh()
                                if (synchronized(gate) { stopping === active }) active.destroyed.await()
                            }
                        } finally { root.complete() }
                    }.also { cleanup = it }
                }
            }
            task.start(); task.await()
        }
    }
    /** Service.onStartCommand only. Unknown/stale IDs never acquire a live usage. */
    fun attach(id: UUID?, host: Host) {
        val lease = synchronized(gate) { entries[id]?.also { it.host = host } }
        lease?.started(host)
        if (lease != null) {
            val valid = !lease.closing && lease.current()
            if (!valid) { synchronized(gate) { lease.closing = true }; lease.fail(CancellationException("Capture intent ended")) }
            try {
                refresh(host)
                if (valid && !lease.closing) lease.completeReady(host)
            } catch (failure: Throwable) {
                synchronized(gate) { lease.closing = true }; lease.fail(failure); throw failure
            }
        } else refresh(host)
    }
    fun refresh(host: Host) {
        val state = synchronized(gate) {
            // A late refresh must not resurrect a terminal host as cleanup-pending after onDestroy.
            if (host.destroyed.isCompleted) { if (stopping === host) stopping = null; return }
            val live = entries.values.filter { !it.closing && it.issuedForBridge() }
            val mask = live.filter { it.host === host }.fold(0) { total, entry -> total or entry.mask }
            val pending = live.any { it.host == null }
            if (mask == 0 && !pending) stopping = host
            mask to pending
        }
        if (state.first != 0) host.applyTypes(state.first) else if (!state.second) host.finish()
    }
    // Keep issued state encapsulated, including registered-but-not-launched cleanup.
    private fun Lease.issuedForBridge(): Boolean = issuedState()
    fun destroyed(host: Host) {
        val lost = synchronized(gate) {
            if (stopping === host) stopping = null
            entries.values.filter { it.host === host }.onEach { it.fail(IllegalStateException("Foreground service ended")) }.filter { !it.closing }.toList()
        }
        lost.forEach { it.notifyLost() }
    }
}
