package com.modi.connect.transports.lan.android

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.transports.ITransportDiscovery
import com.modi.connect.core.transports.TransportObservation
import com.modi.connect.transports.lan.LanServiceObservations
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import java.net.Inet4Address
import java.time.Duration

enum class LanDiscoveryState { New, Starting, Active, Closing, Closed, ReleaseFailed }

/** Application-owned NSD callbacks, metadata only. A service endpoint is never a trusted identity.
 * API 29 resolve cannot be cancelled: close waits for its terminal callback, not just discovery stop.
 * A missing callback therefore leaves Closing, never a false successful release or a new epoch. */
class AndroidLanDiscovery(
    private val native: ILanNsdOperations,
    private val resolveOnDemand: Boolean,
    private val nanoTime: () -> Long = System::nanoTime,
) : ITransportDiscovery {
    constructor(native: ILanNsdOperations, nanoTime: () -> Long = System::nanoTime) : this(
        native = native,
        resolveOnDemand = false,
        nanoTime = nanoTime,
    )
    constructor(context: Context) : this(
        native = AndroidNsdOperations(context.applicationContext),
        resolveOnDemand = true,
    )
    private val gate = Any()
    private val observations = LanServiceObservations()
    private var epoch: LanServiceObservations.Epoch? = null
    private val started = CompletableDeferred<Unit>()
    private val stopped = CompletableDeferred<Unit>()
    private var currentState = LanDiscoveryState.New
    private var stopRequested = false
    private var nativeStopped = false
    private var resolutionEnabled = !resolveOnDemand
    private val pending = linkedMapOf<String, Pending>()
    private val resolvedAtNanos = hashMapOf<String, Long>()
    private var resolving: Pending? = null
    val state get() = synchronized(gate) { currentState }
    private class Pending(val key: String, val service: NsdServiceInfo, val lookup: LanServiceObservations.Epoch.Lookup, var lost: Boolean = false)

    suspend fun start() {
        currentCoroutineContext().ensureActive()
        synchronized(gate) {
            check(currentState == LanDiscoveryState.New) { "LAN discovery cannot be reinitialized" }
            epoch = observations.openEpoch(); currentState = LanDiscoveryState.Starting
        }
        try { native.discover(events) } catch (error: Exception) { fail(error) }
        started.await()
        check(state == LanDiscoveryState.Active) { "LAN discovery stopped during startup" }
    }
    override suspend fun discover(): List<TransportObservation> {
        currentCoroutineContext().ensureActive()
        val shouldPump = synchronized(gate) {
            if (!resolutionEnabled && currentState == LanDiscoveryState.Active) {
                resolutionEnabled = true
                pending.isNotEmpty() && resolving == null
            } else false
        }
        if (shouldPump) pump()
        return observations.discover()
    }
    suspend fun close() {
        synchronized(gate) {
            if (currentState == LanDiscoveryState.New) { currentState = LanDiscoveryState.Closed; nativeStopped = true; stopped.complete(Unit) }
            else if (currentState == LanDiscoveryState.Starting || currentState == LanDiscoveryState.Active) {
                currentState = LanDiscoveryState.Closing; epoch?.close(); resolvedAtNanos.clear(); pending.values.forEach { it.lookup.cancel() }; pending.clear()
                resolving?.lost = true
            }
        }
        requestStopIfStarted()
        // Awaiting this deferred never cancels the native operation when the caller is cancelled.
        stopped.await()
    }
    private fun requestStopIfStarted() {
        val invoke = synchronized(gate) {
            if (currentState == LanDiscoveryState.Closing && started.isCompleted && !stopRequested) { stopRequested = true; true } else false
        }
        if (invoke) try { native.stop(events) } catch (error: Exception) { fail(error) }
    }
    private fun finishIfDrained() {
        if (currentState == LanDiscoveryState.Closing && nativeStopped && resolving == null) {
            currentState = LanDiscoveryState.Closed; stopped.complete(Unit)
        }
    }
    private fun fail(error: Exception) {
        synchronized(gate) {
            if (currentState == LanDiscoveryState.Closed || currentState == LanDiscoveryState.ReleaseFailed) return
            currentState = LanDiscoveryState.ReleaseFailed; epoch?.close(); resolvedAtNanos.clear(); pending.values.forEach { it.lookup.cancel() }; pending.clear()
            resolving?.lost = true
            started.completeExceptionally(error); stopped.completeExceptionally(error)
        }
    }
    private val events = object : NsdManager.DiscoveryListener {
        override fun onDiscoveryStarted(serviceType: String) {
            synchronized(gate) {
                if (currentState == LanDiscoveryState.Starting) currentState = LanDiscoveryState.Active
                started.complete(Unit)
            }
            requestStopIfStarted()
        }
        override fun onDiscoveryStopped(serviceType: String) {
            val unexpected = synchronized(gate) { nativeStopped = true; val unexpected = currentState != LanDiscoveryState.Closing && currentState != LanDiscoveryState.Closed; finishIfDrained(); unexpected }
            if (unexpected) fail(IllegalStateException("LAN discovery stopped unexpectedly"))
        }
        override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) = fail(IllegalStateException("NSD start failed: $errorCode"))
        override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = fail(IllegalStateException("NSD stop failed: $errorCode"))
        override fun onServiceFound(service: NsdServiceInfo) {
            val key = key(service) ?: return
            synchronized(gate) {
                if (currentState != LanDiscoveryState.Active) return
                if (key in pending || (resolving?.key == key && resolving?.lost == false)) return
                val previousNanos = resolvedAtNanos[key]
                if (previousNanos != null && nanoTime() - previousNanos < DUPLICATE_COALESCE_NANOS) return
                if (pending.size >= 128) return
                val lookup = try { epoch!!.beginLookup(key) } catch (_: IllegalStateException) { return }
                pending[key] = Pending(key, service, lookup)
            }
            pump()
        }
        override fun onServiceLost(service: NsdServiceInfo) {
            val key = key(service) ?: return
            synchronized(gate) {
                if (currentState == LanDiscoveryState.Active) {
                    epoch?.lost(key)
                    resolvedAtNanos.remove(key)
                    pending.remove(key)?.lookup?.cancel()
                    if (resolving?.key == key) resolving?.lost = true
                }
            }
        }
    }
    private fun pump() {
        val operation = synchronized(gate) {
            if (!resolutionEnabled || currentState != LanDiscoveryState.Active || resolving != null || pending.isEmpty()) return
            pending.entries.first().let { entry -> pending.remove(entry.key); entry.value.also { resolving = it } }
        }
        val result = object : NsdManager.ResolveListener {
            override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) = resolved(operation, null)
            override fun onServiceResolved(info: NsdServiceInfo) = resolved(operation, info)
        }
        try { native.resolve(operation.service, result) } catch (_: Exception) { resolved(operation, null) }
    }
    private fun resolved(operation: Pending, info: NsdServiceInfo?) {
        synchronized(gate) {
            if (resolving !== operation) return // duplicate terminal callback must not clear a newer resolve
            resolving = null
            if (currentState == LanDiscoveryState.Active && !operation.lost && info != null) {
                try {
                    @Suppress("DEPRECATION")
                    val host = info.host
                    if (host is Inet4Address && info.port in 1..65535 && key(info) == operation.key) {
                        if (operation.lookup.resolve(TransportEndpoint.parse("udp://${host.hostAddress}:${info.port}"), info.serviceName, Duration.ofSeconds(120))) {
                            resolvedAtNanos[operation.key] = nanoTime()
                        }
                    } else operation.lookup.cancel()
                } catch (_: IllegalArgumentException) { operation.lookup.cancel() }
            } else operation.lookup.cancel()
            finishIfDrained()
        }
        pump()
    }
    private fun key(info: NsdServiceInfo): String? {
        val name = info.serviceName ?: return null; val type = info.serviceType ?: return null
        // Android 12 discovery reports "_modi._udp." while resolution reports "._modi._udp".
        // Normalize only the optional boundary dots, never accept another service namespace.
        if (name.isBlank() || name.length > 128 || name.any(Char::isISOControl) || type.removePrefix(".").removeSuffix(".") != "_modi._udp") return null
        return "$name|_modi._udp"
    }
    private companion object {
        const val DUPLICATE_COALESCE_NANOS = 2_000_000_000L
    }
}
