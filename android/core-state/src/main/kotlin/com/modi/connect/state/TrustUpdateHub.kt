package com.modi.connect.state

import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.plugins.PluginFailure
import com.modi.connect.core.plugins.PluginFailureCode
import com.modi.connect.core.trust.ITrustSnapshotObserver
import com.modi.connect.core.trust.ITrustUpdates
import com.modi.connect.core.trust.TrustDomainViewSnapshot
import com.modi.connect.core.trust.TrustSubscriptionSnapshot
import com.modi.connect.core.trust.TrustSubscriptionState
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Cancellable, coalescing trust snapshot subscription hub.
 * Supports both generation-scoped IServiceLease views (ITrustUpdates) and AutoCloseable direct UI handles. */
internal class TrustUpdateHub(private val current: () -> TrustDomainViewSnapshot) {
    private val gate = Any()
    private val scopedListeners = mutableSetOf<ScopedView>()
    private val directListeners = mutableSetOf<DirectHandle>()
    private var closed = false

    val subscriberCount: Int
        get() = synchronized(gate) { scopedListeners.size + directListeners.size }

    fun createScopedView(resources: IResourceScope): ITrustUpdates = ScopedView(resources)

    fun subscribeDirect(observer: ITrustSnapshotObserver): AutoCloseable {
        val handle = DirectHandle(observer)
        synchronized(gate) {
            check(!closed) { "Trust provider released" }
            check(scopedListeners.size + directListeners.size < 128) { "Trust observer budget exceeded" }
            directListeners.add(handle)
        }
        handle.start(current())
        return handle
    }

    fun publish() {
        val scoped: List<ScopedView>
        val direct: List<DirectHandle>
        synchronized(gate) {
            if (closed || (scopedListeners.isEmpty() && directListeners.isEmpty())) return
            scoped = scopedListeners.toList()
            direct = directListeners.toList()
        }
        val snapshot = current()
        scoped.forEach { it.queue.trySend(snapshot) }
        direct.forEach { it.queue.trySend(snapshot) }
    }

    fun close() {
        val direct: List<DirectHandle>
        synchronized(gate) {
            closed = true
            scopedListeners.forEach { it.queue.close() }
            direct = directListeners.toList()
            directListeners.clear()
        }
        direct.forEach { it.close() }
    }

    private inner class ScopedView(private val resources: IResourceScope) : ITrustUpdates {
        val queue = Channel<TrustDomainViewSnapshot>(Channel.CONFLATED)
        private val state = AtomicReference(TrustSubscriptionState.None)
        private val failure = AtomicReference<PluginFailure?>(null)

        override fun getStatus(): TrustSubscriptionSnapshot = TrustSubscriptionSnapshot(state.get(), failure.get())

        override fun subscribe(observer: ITrustSnapshotObserver) {
            check(state.compareAndSet(TrustSubscriptionState.None, TrustSubscriptionState.Active)) {
                "Acquire a new lease after the previous trust subscription has stopped"
            }
            try {
                synchronized(gate) {
                    check(!closed) { "Trust provider released" }
                    check(scopedListeners.size + directListeners.size < 128) { "Trust observer budget exceeded" }
                    scopedListeners.add(this)
                    resources.defer { remove() }
                    queue.trySend(current())
                    resources.launch {
                        try {
                            for (snapshot in queue) {
                                currentCoroutineContext().ensureActive()
                                observer.onSnapshot(snapshot)
                            }
                        } catch (error: Throwable) {
                            if (error !is CancellationException || currentCoroutineContext().isActive) fail()
                            throw error
                        } finally {
                            state.compareAndSet(TrustSubscriptionState.Active, TrustSubscriptionState.Stopped)
                        }
                    }
                }
            } catch (error: Throwable) {
                fail()
                remove()
                throw error
            }
        }

        private fun fail() {
            failure.set(PluginFailure(PluginFailureCode.InternalFailure, "Trust observer callback or registration failed"))
            state.set(TrustSubscriptionState.Failed)
        }

        private fun remove() {
            synchronized(gate) {
                scopedListeners.remove(this)
                queue.close()
            }
            state.compareAndSet(TrustSubscriptionState.Active, TrustSubscriptionState.Stopped)
        }
    }

    private inner class DirectHandle(private val observer: ITrustSnapshotObserver) : AutoCloseable {
        val queue = Channel<TrustDomainViewSnapshot>(Channel.CONFLATED)
        private val job = SupervisorJob()
        private val scope = CoroutineScope(job + Dispatchers.Default)
        private val closedFlag = AtomicBoolean(false)

        fun start(initial: TrustDomainViewSnapshot) {
            queue.trySend(initial)
            scope.launch {
                try {
                    for (snapshot in queue) {
                        ensureActive()
                        observer.onSnapshot(snapshot)
                    }
                } catch (_: Throwable) {
                    close()
                }
            }
        }

        override fun close() {
            if (!closedFlag.compareAndSet(false, true)) return
            synchronized(gate) { directListeners.remove(this) }
            queue.close()
            job.cancel()
        }
    }
}
