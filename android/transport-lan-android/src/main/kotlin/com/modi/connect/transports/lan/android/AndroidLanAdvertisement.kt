package com.modi.connect.transports.lan.android

import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

enum class LanAdvertisementState { New, Starting, Active, Closing, Closed, ReleaseFailed }

/** One listener-bound advertisement. A renamed NSD instance remains reachability text, not a PeerId. */
class AndroidLanAdvertisement(private val native: ILanNsdRegistrationOperations, serviceName: String, port: Int) {
    private val gate = Any()
    private val service: NsdServiceInfo
    private val started = CompletableDeferred<Unit>()
    private val stopped = CompletableDeferred<Unit>()
    private var currentState = LanAdvertisementState.New
    private var stopRequested = false
    private var actualName: String? = null
    val state get() = synchronized(gate) { currentState }
    val registeredName get() = synchronized(gate) { actualName }
    init {
        require(serviceName.isNotBlank() && serviceName.toByteArray(Charsets.UTF_8).size <= 63 && serviceName.none { it.isISOControl() || it == '.' || it == '\\' } && port in 1..65535)
        service = NsdServiceInfo().apply { this.serviceName = serviceName; serviceType = "_modi._udp."; this.port = port }
    }
    suspend fun start() {
        currentCoroutineContext().ensureActive()
        synchronized(gate) { check(currentState == LanAdvertisementState.New); currentState = LanAdvertisementState.Starting }
        try { native.register(service, events) } catch (error: Exception) { fail(error) }
        started.await(); check(state == LanAdvertisementState.Active) { "LAN advertisement stopped during startup" }
    }
    suspend fun close() {
        synchronized(gate) {
            if (currentState == LanAdvertisementState.New) { currentState = LanAdvertisementState.Closed; stopped.complete(Unit) }
            else if (currentState == LanAdvertisementState.Starting || currentState == LanAdvertisementState.Active) currentState = LanAdvertisementState.Closing
        }
        requestUnregisterIfStarted(); stopped.await()
    }
    private fun requestUnregisterIfStarted() {
        val invoke = synchronized(gate) {
            if (currentState == LanAdvertisementState.Closing && started.isCompleted && !stopRequested) { stopRequested = true; true } else false
        }
        if (invoke) try { native.unregister(events) } catch (error: Exception) { fail(error) }
    }
    private fun fail(error: Exception) = synchronized(gate) {
        if (currentState != LanAdvertisementState.Closed && currentState != LanAdvertisementState.ReleaseFailed) {
            currentState = LanAdvertisementState.ReleaseFailed; started.completeExceptionally(error); stopped.completeExceptionally(error)
        }
        Unit
    }
    private val events = object : NsdManager.RegistrationListener {
        override fun onServiceRegistered(info: NsdServiceInfo) {
            synchronized(gate) {
                if (currentState != LanAdvertisementState.Starting && currentState != LanAdvertisementState.Closing) return
                actualName = info.serviceName
                if (currentState == LanAdvertisementState.Starting) currentState = LanAdvertisementState.Active
                started.complete(Unit)
            }
            requestUnregisterIfStarted()
        }
        override fun onServiceUnregistered(info: NsdServiceInfo) {
            val unexpected = synchronized(gate) {
                if (currentState == LanAdvertisementState.Closing) { currentState = LanAdvertisementState.Closed; stopped.complete(Unit); false }
                else currentState != LanAdvertisementState.Closed
            }
            if (unexpected) fail(IllegalStateException("LAN advertisement disappeared unexpectedly"))
        }
        override fun onRegistrationFailed(info: NsdServiceInfo, errorCode: Int) = fail(IllegalStateException("NSD register failed: $errorCode"))
        override fun onUnregistrationFailed(info: NsdServiceInfo, errorCode: Int) = fail(IllegalStateException("NSD unregister failed: $errorCode"))
    }
}
