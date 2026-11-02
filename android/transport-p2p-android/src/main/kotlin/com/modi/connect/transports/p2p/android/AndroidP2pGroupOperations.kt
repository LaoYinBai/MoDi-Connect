package com.modi.connect.transports.p2p.android

import android.content.Context
import android.content.BroadcastReceiver
import android.content.Intent
import android.content.IntentFilter
import android.os.Build
import android.net.wifi.p2p.*
import kotlinx.coroutines.*
import java.net.Inet4Address
import java.security.MessageDigest

/** Public framework calls from the 1.0.8 GO path, with owned channel and terminal callback joins.
 * No permission UI, global retries, protocol bytes or Group ownership inferred merely from observation. */
internal class AndroidP2pGroupOperations(context: Context) : IAndroidP2pGroupOperations {
    private val context = context.applicationContext
    private val receiverGate = Any()
    private val receivers = mutableSetOf<BroadcastReceiver>()
    private val observer = AndroidP2pObserver(this.context)
    private val manager by lazy { this.context.getSystemService(WifiP2pManager::class.java) }
    private val ownedChannel = lazy { checkNotNull(manager.initialize(this.context, this.context.mainLooper, null)) }
    private val channel get() = ownedChannel.value
    private fun preflight() {
        val status = observer.preflight()
        if (status == P2pObservationAvailability.PermissionRequired) throw SecurityException("P2P requires explicit system permission")
        check(status == P2pObservationAvailability.Available) { "P2P unavailable: $status" }
    }
    override suspend fun observe(): AndroidP2pGroupSnapshot? {
        preflight(); val info = CompletableDeferred<WifiP2pInfo?>(); val group = CompletableDeferred<WifiP2pGroup?>()
        manager.requestConnectionInfo(channel) { info.complete(it) }; manager.requestGroupInfo(channel) { group.complete(it) }
        val connection = withContext(NonCancellable) { info.await() }; val membership = withContext(NonCancellable) { group.await() }
        if (connection?.groupFormed != true && membership == null) return null
        check(connection?.groupFormed == true && membership != null) { "Inconsistent P2P group" }
        val identity = listOf(membership.networkName, membership.passphrase, membership.owner?.deviceAddress, membership.`interface`).joinToString("\u0000")
        val fingerprint = MessageDigest.getInstance("SHA-256").digest(identity.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
        return AndroidP2pGroupSnapshot((connection.groupOwnerAddress as? Inet4Address)?.hostAddress, connection.isGroupOwner, fingerprint)
    }
    override suspend fun create() {
        preflight(); currentCoroutineContext().ensureActive()
        val ready = CompletableDeferred<Unit>(); var accepted = false
        fun query() { manager.requestConnectionInfo(channel) { info ->
            if (info?.groupFormed == true && info.isGroupOwner && info.groupOwnerAddress != null) ready.complete(Unit)
        } }
        val receiver = object : BroadcastReceiver() { override fun onReceive(context: Context, intent: Intent) {
            if (intent.action == WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION) query()
        } }
        val filter = IntentFilter(WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION)
        if (Build.VERSION.SDK_INT >= 33) context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
        else @Suppress("UnspecifiedRegisterReceiverFlag") context.registerReceiver(receiver, filter)
        synchronized(receiverGate) { receivers.add(receiver) }
        try {
            withContext(NonCancellable) {
                action { manager.createGroup(channel, it) }; accepted = true; query()
                // Same 15-second Group-formation window as the accepted 1.0.8 path, not an increased timeout.
                withTimeout(15000) { ready.await() }
            }
        } catch (error: Throwable) {
            if (accepted) throw P2pCreateOutcomeUnknownException(error)
            throw error
        } finally {
            try { context.unregisterReceiver(receiver); synchronized(receiverGate) { receivers.remove(receiver) } }
            catch (cleanup: Exception) { if (accepted) throw P2pCreateOutcomeUnknownException(cleanup) else throw cleanup }
        }
    }
    override suspend fun remove() { preflight(); action { manager.removeGroup(channel, it) } }
    private suspend fun action(invoke: (WifiP2pManager.ActionListener) -> Unit) {
        val done = CompletableDeferred<Unit>()
        invoke(object : WifiP2pManager.ActionListener {
            override fun onSuccess() { done.complete(Unit) }
            override fun onFailure(reason: Int) { done.completeExceptionally(IllegalStateException("P2P operation rejected: $reason")) }
        })
        withContext(NonCancellable) { done.await() } // Cancellation cannot abandon a late system mutation.
    }
    override fun close() {
        val owned = synchronized(receiverGate) { receivers.toList() }; val errors = mutableListOf<Exception>()
        for (receiver in owned) try { context.unregisterReceiver(receiver); synchronized(receiverGate) { receivers.remove(receiver) } } catch (error: Exception) { errors.add(error) }
        if (ownedChannel.isInitialized()) channel.close()
        if (errors.isNotEmpty()) throw IllegalStateException("Owned P2P receiver cleanup incomplete", errors.first()).also { error -> errors.drop(1).forEach(error::addSuppressed) }
    }
}
