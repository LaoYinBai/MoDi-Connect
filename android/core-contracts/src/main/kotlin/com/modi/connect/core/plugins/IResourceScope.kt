package com.modi.connect.core.plugins

/** Host-bound cooperative resource ownership, not malicious-code isolation or host-wide control. */
interface IResourceScope {
    fun launch(backgroundWork: suspend () -> Unit): IOwnedWork
    fun defer(cleanup: suspend () -> Unit)
}

interface IOwnedWork {
    suspend fun awaitCompletion()
    /** Request only. Await actual completion separately. */
    fun requestCancel()
}

/** Owner is stopping: registration rejected, distinct from budget exhaustion or cleanup failure. */
class ResourceScopeStoppedException : IllegalStateException("Owner no longer accepts work")
