package com.modi.connect.platform.lifecycle

import kotlinx.coroutines.*

/** One process-owned compatibility backend. UI callers only borrow get(); they never own shutdown.
 * Startup failures are retained, and shutdown cancellation ends only the caller's wait.
 */
internal class ApplicationBackendOwner<T : Any>(private val create: () -> T, private val start: (T) -> Unit, private val stop: suspend (T) -> Unit) {
    private val gate = Any()
    private var instance: T? = null
    private var attempted = false
    private var startupFailure: Throwable? = null
    private var closing: Deferred<Unit>? = null
    fun get(): T = synchronized(gate) {
        check(closing == null) { "Application backend is stopping or stopped" }
        startupFailure?.let { throw it }
        instance?.let { return@synchronized it }
        check(!attempted) { "Backend startup did not complete" }; attempted = true
        try { create().also { instance = it; start(it) } }
        catch (error: Throwable) { startupFailure = error; throw error }
    }
    suspend fun shutdown() {
        val operation = synchronized(gate) {
            closing ?: run {
                val job = SupervisorJob()
                CoroutineScope(job + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        val owned = synchronized(gate) { instance }
                        if (owned != null) stop(owned)
                        else synchronized(gate) { startupFailure }?.let { throw it }
                        Unit
                    } finally { job.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); operation.await()
    }
}
