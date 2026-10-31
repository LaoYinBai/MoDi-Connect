package com.modi.connect.ui.link

import kotlinx.coroutines.CompletableDeferred

/** One scanner's use cases and in-flight frames. Never owns a process-wide camera provider. */
internal class ScannerBindingOwner {
    private val gate = Any()
    @Volatile var isActive = true
        private set
    private var begun = false
    private var unbind: (() -> Unit)? = null
    private var failure: Throwable? = null
    private var frames = 0
    private val drained = CompletableDeferred<Unit>()

    fun begin(): Boolean = synchronized(gate) {
        if (!isActive || begun) false else { begun = true; true }
    }
    fun bind(release: () -> Unit, bind: () -> Unit): Boolean = synchronized(gate) {
        if (!isActive) return@synchronized false
        check(begun && unbind == null)
        // Register first: even a partially failed native binding needs this exact cleanup.
        unbind = release
        bind()
        true
    }
    fun beginFrame(): Boolean = synchronized(gate) {
        if (!isActive) false else { frames++; true }
    }
    fun endFrame() = synchronized(gate) {
        check(frames > 0); frames--
        if (!isActive && frames == 0) drained.complete(Unit)
        Unit
    }
    fun requestStop() = synchronized(gate) {
        if (isActive) {
            isActive = false
            try { unbind?.invoke() } catch (error: Exception) { failure = error }
            if (frames == 0) drained.complete(Unit)
        }
    }
    suspend fun awaitFrames() = drained.await()
    fun ensureStopped() { requestStop(); synchronized(gate) { failure?.let { throw it } } }
}
