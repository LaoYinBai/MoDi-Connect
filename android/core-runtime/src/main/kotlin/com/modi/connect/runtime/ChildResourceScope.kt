package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*

internal class ChildResourceScope(private val scope: OwnedResourceScope) : IChildResourceScope {
    private val gate = Any()
    internal var registration: AutoCloseable? = null
    private var releaseTask: Deferred<Unit>? = null
    override val resources: IResourceScope get() = scope
    override suspend fun release() {
        val task = synchronized(gate) {
            releaseTask ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try { scope.stop(); registration?.close(); Unit } // Detach after success only.
                    finally { root.complete() }
                }.also { releaseTask = it }
            }
        }
        task.start(); task.await()
    }
}
