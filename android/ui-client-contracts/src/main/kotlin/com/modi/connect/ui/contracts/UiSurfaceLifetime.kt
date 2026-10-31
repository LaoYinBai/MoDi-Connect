package com.modi.connect.ui.contracts

import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/** Cooperative UI ownership helper, not a sandbox. No backend lifetime authority.
 * Native composition must call attach/detach on its UI dispatcher. A cancelled wait never abandons cleanup.
 */
class UiSurfaceLifetime(private val dispatcher: CoroutineDispatcher) {
    private val gate = Any()
    private val work = SupervisorJob()
    private val failures = mutableListOf<Throwable>()
    val scope = CoroutineScope(work + dispatcher + CoroutineExceptionHandler { _, error ->
        synchronized(gate) { failures.add(error) }
        requestStop()
    })
    private val mutableVisible = MutableStateFlow(true)
    val visible: StateFlow<Boolean> = mutableVisible.asStateFlow()
    private val detached = CompletableDeferred<Unit>()
    private val cleanups = mutableListOf<suspend () -> Unit>()
    private val attachedJobs = mutableSetOf<Job>()
    private var entered = false
    private var stopping = false
    private var cleanup: Deferred<Unit>? = null
    @Volatile var isStopped = false
        private set

    fun attach() { check(tryAttach()) { "UI surface already attached or stopping" } }
    fun tryAttach(): Boolean = synchronized(gate) {
        if (entered || stopping) false else { entered = true; true }
    }
    fun detach() {
        synchronized(gate) { check(entered) { "Unattached UI surface" }; detached.complete(Unit) }
        requestStop()
    }
    fun defer(cleanup: suspend () -> Unit) = synchronized(gate) {
        check(!stopping) { "UI surface is stopping" }
        cleanups.add(cleanup)
    }
    /** Track Compose-owned scopes without retaining already completed pages. */
    fun track(job: Job) {
        synchronized(gate) { check(!stopping) { "UI surface is stopping" }; attachedJobs.add(job) }
        job.invokeOnCompletion { synchronized(gate) { attachedJobs.remove(job) } }
    }
    fun requestStop() {
        val operation = synchronized(gate) {
            cleanup ?: run {
                stopping = true
                mutableVisible.value = false
                val waitForDetach = entered
                val ownedCleanups = cleanups.asReversed().toList()
                val cleanupRoot = SupervisorJob()
                CoroutineScope(cleanupRoot + dispatcher).async(start = CoroutineStart.LAZY) {
                    try {
                        if (waitForDetach) detached.await()
                        work.cancelAndJoin()
                        val jobs = synchronized(gate) { attachedJobs.toList() }
                        jobs.forEach { it.cancel() }; jobs.forEach { it.join() }
                        val errors = synchronized(gate) { failures.toMutableList() }
                        for (release in ownedCleanups) try { release() } catch (error: Exception) { errors.add(error) }
                        if (errors.isNotEmpty()) throw IllegalStateException("UI resource cleanup failed", errors.first()).also {
                            errors.drop(1).forEach(it::addSuppressed)
                        }
                        isStopped = true
                    } finally { cleanupRoot.complete() }
                }.also { cleanup = it }
            }
        }
        operation.start()
    }
    suspend fun stop() { requestStop(); checkNotNull(synchronized(gate) { cleanup }).await() }
}
