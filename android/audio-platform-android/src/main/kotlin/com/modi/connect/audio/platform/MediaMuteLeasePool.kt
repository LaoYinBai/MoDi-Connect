package com.modi.connect.audio.platform

import java.io.IOException

/** Audio-owned system resource usage; no caller can restore another capture's volume. */
internal interface IMediaMuteLease {
    val active: Boolean
    fun enforceMute(): Boolean
    fun release(): Boolean
}

/** One pool per application's media-volume resource, not one per business instance.
 * The durable ledger still precedes the first mute. A failed last cleanup keeps ownership
 * and blocks replacement; a new operation cannot overwrite an unreconciled crash ledger.
 */
internal class MediaMuteLeasePool(storage: MuteLedgerStorage, private val volume: MediaVolumeController) {
    private val gate = Any()
    private val recovery = MuteRecoveryStore(storage)
    private val usages = mutableSetOf<Usage>()
    private var cleanupPending = false

    fun acquire(nowEpochMillis: Long): IMediaMuteLease = synchronized(gate) {
        check(!cleanupPending) { "Previous media-volume cleanup has not completed" }
        if (usages.isEmpty()) {
            check(!recovery.isActive()) { "Reconcile the existing media-volume ledger before capture" }
            if (!recovery.recordBeforeMute(volume, nowEpochMillis)) throw IOException("Media-volume ledger/mute failed")
        }
        Usage().also(usages::add)
    }

    fun restoreIfIdle(): Boolean = synchronized(gate) {
        if (usages.isNotEmpty()) false else recovery.restoreAndClear(volume)
    }

    fun reconcileOnColdStart(nowEpochMillis: Long): MuteReconcileResult = synchronized(gate) {
        if (usages.isNotEmpty()) MuteReconcileResult.NONE else recovery.reconcileOnColdStart(volume, nowEpochMillis)
    }

    private inner class Usage : IMediaMuteLease {
        override val active: Boolean get() = synchronized(gate) { this in usages && !cleanupPending }
        override fun enforceMute(): Boolean = synchronized(gate) {
            if (this !in usages || cleanupPending) return@synchronized false
            if (volume.current != 0) volume.set(0)
            true
        }
        override fun release(): Boolean = synchronized(gate) {
            if (this !in usages) return@synchronized true
            if (usages.size > 1) { usages.remove(this); return@synchronized true }
            cleanupPending = true
            if (!recovery.restoreAndClear(volume)) return@synchronized false
            usages.remove(this)
            cleanupPending = false
            true
        }
    }
}
