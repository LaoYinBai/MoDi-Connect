package com.modi.connect.sessions

import com.modi.connect.core.sessions.*
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import java.util.concurrent.atomic.AtomicReference

/** Same metadata gate as the directory. User callbacks run exclusively on their binding-owned worker. */
internal class SessionUpdateHub(private val gate: Any, private val current: () -> SessionDirectorySnapshot) {
    private val listeners = mutableSetOf<View>()
    private var closed = false
    val hasSubscribers: Boolean get() = synchronized(gate) { listeners.isNotEmpty() }
    fun createView(caller: PluginInstanceId, resources: IResourceScope): ISessionUpdates = View(caller, resources)
    fun publish(snapshot: SessionDirectorySnapshot) = synchronized(gate) { listeners.forEach { it.queue.trySend(snapshot) } }
    fun close() = synchronized(gate) { closed = true; listeners.forEach { it.queue.close() } }
    private inner class View(private val caller: PluginInstanceId, private val resources: IResourceScope) : ISessionUpdates {
        val queue = Channel<SessionDirectorySnapshot>(Channel.CONFLATED)
        private val state = AtomicReference(SessionSubscriptionState.None)
        private val failure = AtomicReference<PluginFailure?>(null)
        override fun getStatus() = SessionSubscriptionSnapshot(state.get(), failure.get())
        override fun subscribe(observer: ISessionSnapshotObserver) {
            check(state.compareAndSet(SessionSubscriptionState.None, SessionSubscriptionState.Active)) { "Acquire a new lease after the prior subscription stops" }
            try {
                synchronized(gate) {
                    check(!closed) { "Session provider released" }; check(listeners.size < 128) { "Observer budget exceeded" }
                    listeners.add(this)
                    resources.defer { remove() }
                    queue.trySend(current())
                    resources.launch {
                        try {
                            for (snapshot in queue) {
                                currentCoroutineContext().ensureActive()
                                observer.onSnapshot(SessionRegistry.filter(snapshot, caller))
                            }
                        } catch (error: Throwable) {
                            if (error !is CancellationException || currentCoroutineContext().isActive) fail()
                            throw error
                        } finally { state.compareAndSet(SessionSubscriptionState.Active, SessionSubscriptionState.Stopped) }
                    }
                }
            } catch (error: Throwable) { fail(); remove(); throw error }
        }
        private fun fail() {
            failure.set(PluginFailure(PluginFailureCode.InternalFailure, "Session observer callback or registration failed"))
            state.set(SessionSubscriptionState.Failed)
        }
        private fun remove() {
            synchronized(gate) { listeners.remove(this); queue.close() }
            state.compareAndSet(SessionSubscriptionState.Active, SessionSubscriptionState.Stopped)
        }
    }
}
