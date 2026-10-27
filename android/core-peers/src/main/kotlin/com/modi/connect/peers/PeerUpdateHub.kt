package com.modi.connect.peers

import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import java.util.concurrent.atomic.AtomicReference

/** Same metadata gate as the directory. User callbacks run exclusively on their binding-owned worker. */
internal class PeerUpdateHub(private val gate: Any, private val current: () -> PeerDirectorySnapshot) {
    private val listeners = mutableSetOf<View>()
    private var closed = false
    val hasSubscribers: Boolean get() = synchronized(gate) { listeners.isNotEmpty() }
    fun createView(caller: PluginInstanceId, resources: IResourceScope): IPeerUpdates = View(caller, resources)
    fun publish(snapshot: PeerDirectorySnapshot) = synchronized(gate) { listeners.forEach { it.queue.trySend(snapshot) } }
    fun close() = synchronized(gate) { closed = true; listeners.forEach { it.queue.close() } }
    private inner class View(private val caller: PluginInstanceId, private val resources: IResourceScope) : IPeerUpdates {
        val queue = Channel<PeerDirectorySnapshot>(Channel.CONFLATED)
        private val state = AtomicReference(PeerSubscriptionState.None)
        private val failure = AtomicReference<PluginFailure?>(null)
        override fun getStatus() = PeerSubscriptionSnapshot(state.get(), failure.get())
        override fun subscribe(observer: IPeerSnapshotObserver) {
            check(state.compareAndSet(PeerSubscriptionState.None, PeerSubscriptionState.Active)) { "Acquire a new lease after the prior subscription stops" }
            try {
                synchronized(gate) {
                    check(!closed) { "Peer provider released" }; check(listeners.size < 128) { "Observer budget exceeded" }
                    listeners.add(this)
                    resources.defer { remove() }
                    queue.trySend(current())
                    resources.launch {
                        try {
                            for (snapshot in queue) {
                                currentCoroutineContext().ensureActive()
                                observer.onSnapshot(snapshot.copy(targets = java.util.Collections.unmodifiableList(snapshot.targets.filter { it.ownerId == caller })))
                            }
                        } catch (error: Throwable) {
                            if (error !is CancellationException || currentCoroutineContext().isActive) fail()
                            throw error
                        } finally { state.compareAndSet(PeerSubscriptionState.Active, PeerSubscriptionState.Stopped) }
                    }
                }
            } catch (error: Throwable) { fail(); remove(); throw error }
        }
        private fun fail() {
            failure.set(PluginFailure(PluginFailureCode.InternalFailure, "Peer observer callback or registration failed"))
            state.set(PeerSubscriptionState.Failed)
        }
        private fun remove() {
            synchronized(gate) { listeners.remove(this); queue.close() }
            state.compareAndSet(PeerSubscriptionState.Active, PeerSubscriptionState.Stopped)
        }
    }
}
