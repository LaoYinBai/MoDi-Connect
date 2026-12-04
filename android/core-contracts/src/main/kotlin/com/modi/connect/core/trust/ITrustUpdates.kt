package com.modi.connect.core.trust

import com.modi.connect.core.plugins.PluginFailure

enum class TrustSubscriptionState {
    None,
    Active,
    Stopped,
    Failed,
}

data class TrustSubscriptionSnapshot(
    val state: TrustSubscriptionState,
    val failure: PluginFailure? = null,
)

interface ITrustSnapshotObserver {
    fun onSnapshot(snapshot: TrustDomainViewSnapshot)
}

/** One generation/lease-scoped latest-state subscription per service lease (trust.updates 0.1.0).
 * Releasing the service lease cancels and joins delivery without stopping backend sessions or state. */
interface ITrustUpdates {
    fun subscribe(observer: ITrustSnapshotObserver)
    fun getStatus(): TrustSubscriptionSnapshot
}
