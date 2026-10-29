package com.modi.connect.transports.p2p.android

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.net.wifi.WifiManager
import android.net.wifi.p2p.WifiP2pGroup
import android.net.wifi.p2p.WifiP2pInfo
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import java.net.Inet4Address
import java.util.concurrent.atomic.AtomicBoolean

enum class P2pObservationAvailability { Available, HardwareUnavailable, ConfigurationMissing, PermissionRequired, WifiDisabled }
enum class P2pObservedGroupState { Absent, Present, Inconsistent }

/** Android GO is a network role, NOT evidence that this app created/owns the global Group. */
data class P2pGroupObservation(val state: P2pObservedGroupState, val ownerIpv4: String?, val deviceIsGroupOwner: Boolean) {
    val grantsOwnership: Boolean get() = false
}

/** Read-only platform baseline. No peer search, invitation, group creation/removal, or implicit permission UI.
 * Owns only its command channel; closing it does not claim another app's Group has been removed. */
class AndroidP2pObserver(context: Context) {
    private val context = context.applicationContext
    fun preflight(): P2pObservationAvailability {
        if (!context.packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI_DIRECT)) return P2pObservationAvailability.HardwareUnavailable
        if (arrayOf(Manifest.permission.ACCESS_WIFI_STATE, Manifest.permission.CHANGE_WIFI_STATE)
                .any { context.checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }) return P2pObservationAvailability.ConfigurationMissing
        val permission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
        if (context.checkSelfPermission(permission) != PackageManager.PERMISSION_GRANTED) return P2pObservationAvailability.PermissionRequired
        if (!context.getSystemService(WifiManager::class.java).isWifiEnabled) return P2pObservationAvailability.WifiDisabled
        return P2pObservationAvailability.Available
    }
    suspend fun observe(): P2pGroupObservation {
        currentCoroutineContext().ensureActive()
        val prerequisite = preflight()
        if (prerequisite == P2pObservationAvailability.PermissionRequired) throw SecurityException("P2P system observation requires manual platform permission")
        check(prerequisite == P2pObservationAvailability.Available) { "P2P observation unavailable: $prerequisite" }
        val manager = context.getSystemService(WifiP2pManager::class.java)
        val info = CompletableDeferred<WifiP2pInfo?>(); val group = CompletableDeferred<WifiP2pGroup?>(); val live = AtomicBoolean(true)
        val channel = manager.initialize(context, context.mainLooper) {
            if (live.get()) {
                val error = IllegalStateException("P2P command channel disconnected")
                info.completeExceptionally(error); group.completeExceptionally(error)
            }
        } ?: error("P2P command channel unavailable")
        try {
            manager.requestConnectionInfo(channel) { if (live.get()) info.complete(it) }
            manager.requestGroupInfo(channel) { if (live.get()) group.complete(it) }
            val connection = info.await(); val membership = group.await()
            val state = when {
                connection?.groupFormed != true && membership == null -> P2pObservedGroupState.Absent
                connection?.groupFormed == true && membership != null -> P2pObservedGroupState.Present
                else -> P2pObservedGroupState.Inconsistent
            }
            return P2pGroupObservation(state, (connection?.groupOwnerAddress as? Inet4Address)?.hostAddress,
                state == P2pObservedGroupState.Present && connection?.isGroupOwner == true)
        } finally { live.set(false); channel.close() }
    }
}
