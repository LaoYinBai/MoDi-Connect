package com.modi.connect.runtime

import com.modi.connect.core.plugins.ResourceScopeStoppedException

import com.modi.connect.core.plugins.IOwnedWork
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.plugins.IChildResourceScope
import com.modi.connect.core.plugins.IChildResourceScopeFactory
import kotlinx.coroutines.*

enum class ResourceScopeState { Active, Stopping, Stopped, Failed }
class OwnedCleanupException(val failures: List<Throwable>) : Exception("Owned cleanup failed", failures.firstOrNull()) {
    init { failures.drop(1).forEach(::addSuppressed) }
}

/** Per-owner lifecycle. No global lock across suspension, no hidden restart or forced termination. */
class OwnedResourceScope(private val maximumEntries: Int = 256) : IChildResourceScopeFactory {
    private var childDepth = 0
    override fun createChild(): IChildResourceScope = synchronized(gate) {
        ensureActive(); check(childDepth < 32) { "Resource nesting budget exceeded" }
        val child = OwnedResourceScope(maximumEntries).also { it.childDepth = childDepth + 1 }
        val lease = ChildResourceScope(child)
        lease.registration = trackCleanup(lease::release, child)
        lease
    }
    init { require(maximumEntries > 0) }
    private val gate = Any()
    private val workRoot = SupervisorJob()
    private val workScope = CoroutineScope(workRoot + Dispatchers.Default)
    internal val stoppingSignal = CompletableDeferred<Unit>()
    private val work = mutableListOf<OwnedWork>()
    private val cleanups = mutableListOf<suspend () -> Unit>()
    private val children = mutableSetOf<OwnedResourceScope>()
    private val recordedWorkFailures = mutableListOf<Throwable>()
    val workFailures: List<Throwable> get() = synchronized(gate) { recordedWorkFailures.toList() }
    val pendingCleanupCount: Int get() = synchronized(gate) { cleanups.size }
    internal var workFaulted: ((Throwable) -> Unit)? = null
    private var stopped: Deferred<Unit>? = null
    @Volatile var state = ResourceScopeState.Active
        private set

    override fun launch(backgroundWork: suspend () -> Unit): IOwnedWork {
        val owned = synchronized(gate) {
            ensureActive()
            OwnedWork(workScope.async(start = CoroutineStart.LAZY) { backgroundWork() }).also { item ->
                work.add(item)
                item.completion.invokeOnCompletion { cause ->
                    if (cause != null && cause !is CancellationException) {
                        reportChildWorkFailure(cause)
                    }
                }
            }
        }
        owned.completion.start()
        return owned
    }

    override fun defer(cleanup: suspend () -> Unit) { trackCleanup(cleanup) }
    internal fun reportChildWorkFailure(error: Throwable) {
        synchronized(gate) { recordedWorkFailures.add(error) }
        workFaulted?.invoke(error)
    }
    internal fun trackCleanup(cleanup: suspend () -> Unit, child: OwnedResourceScope? = null): AutoCloseable {
        val slot: suspend () -> Unit = { cleanup() }
        synchronized(gate) { ensureActive(); cleanups.add(slot); if (child != null) children.add(child) }
        return AutoCloseable {
            synchronized(gate) { if (state == ResourceScopeState.Active) { cleanups.remove(slot); if (child != null) children.remove(child) } }
        }
    }

    fun requestStop() {
        val nested = synchronized(gate) { if (state == ResourceScopeState.Active) state = ResourceScopeState.Stopping; children.toList() }
        nested.forEach { it.requestStop() }
        // Never run cancellation callbacks under the registration lock.
        stoppingSignal.complete(Unit)
        workRoot.cancel()
    }

    /** Caller cancellation only leaves this wait; the retained independent cleanup continues. */
    suspend fun stop() {
        requestStop()
        val stop = synchronized(gate) {
            stopped ?: run {
                val owned = work.toList()
                val effects = cleanups.asReversed().toList()
                val cleanupRoot = SupervisorJob()
                CoroutineScope(cleanupRoot + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try { stopCore(owned, effects) } finally { cleanupRoot.complete() }
                }.also { stopped = it }
            }
        }
        stop.start()
        stop.await()
    }

    private suspend fun stopCore(owned: List<OwnedWork>, effects: List<suspend () -> Unit>) {
        val errors = mutableListOf<Throwable>()
        val failedCleanups = mutableListOf<suspend () -> Unit>()
        for (item in owned) {
            try { item.awaitCompletion() }
            catch (_: CancellationException) { }
            catch (_: Exception) { /* Work failure was reported separately; termination is still joined. */ }
        }
        workRoot.join()
        for (cleanup in effects) {
            try { cleanup() } catch (error: Exception) { errors.add(error); failedCleanups.add(cleanup) }
        }
        synchronized(gate) {
            work.clear()
            cleanups.clear()
            cleanups.addAll(failedCleanups.asReversed())
            if (errors.isEmpty()) children.clear()
            state = if (errors.isEmpty()) ResourceScopeState.Stopped else ResourceScopeState.Failed
        }
        if (errors.isNotEmpty()) throw OwnedCleanupException(errors.toList())
    }

    private fun ensureActive() {
        if (state != ResourceScopeState.Active) throw ResourceScopeStoppedException()
        check(work.size + cleanups.size < maximumEntries) { "Owner resource budget exceeded" }
    }

    private class OwnedWork(val completion: Deferred<Unit>) : IOwnedWork {
        override suspend fun awaitCompletion() { completion.await() }
        override fun requestCancel() { completion.cancel() }
    }
}
