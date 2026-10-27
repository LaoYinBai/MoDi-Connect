package com.modi.connect.core.peers

import com.modi.connect.core.plugins.PluginFailure

enum class PeerSubscriptionState { None, Active, Stopped, Failed }
data class PeerSubscriptionSnapshot(val state: PeerSubscriptionState, val failure: PluginFailure? = null)
fun interface IPeerSnapshotObserver { fun onSnapshot(snapshot: PeerDirectorySnapshot) }

/** One conflated latest-state subscription per service lease. Release joins delivery.
 * A callback must not synchronously wait for release of its own lease. */
interface IPeerUpdates {
    fun subscribe(observer: IPeerSnapshotObserver)
    fun getStatus(): PeerSubscriptionSnapshot
}
