package com.modi.connect.transports.lan.android

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.util.Log
import java.util.concurrent.atomic.AtomicBoolean

/** Uses only the public Android framework. No Activity, legacy factory, socket probe or pairing. */
internal class AndroidNsdOperations(context: Context) : ILanNsdOperations, ILanNsdRegistrationOperations {
    private val manager = context.getSystemService(NsdManager::class.java)
    private val wifi = context.getSystemService(WifiManager::class.java)
    private val gate = Any()
    private var multicast: WifiManager.MulticastLock? = null
    private var users = 0
    private var discovery: NsdManager.DiscoveryListener? = null
    private var registration: NsdManager.RegistrationListener? = null
    private fun retain(): () -> Unit {
        synchronized(gate) {
            if (users == 0) multicast = wifi.createMulticastLock("modi.nextcore.lan").apply { setReferenceCounted(false); acquire() }
            users++
        }
        val released = AtomicBoolean()
        return { if (released.compareAndSet(false, true)) synchronized(gate) { users--; if (users == 0) { multicast!!.release(); multicast = null } } }
    }
    override fun discover(events: NsdManager.DiscoveryListener) {
        val release = retain()
        val listener = object : NsdManager.DiscoveryListener {
            private var reported = false
            override fun onDiscoveryStarted(type: String) { Log.d("MoDiLanNsd", "discovery started"); events.onDiscoveryStarted(type) }
            override fun onDiscoveryStopped(type: String) { release(); Log.d("MoDiLanNsd", "discovery stopped"); events.onDiscoveryStopped(type) }
            override fun onStartDiscoveryFailed(type: String, code: Int) { release(); events.onStartDiscoveryFailed(type, code) }
            override fun onStopDiscoveryFailed(type: String, code: Int) = events.onStopDiscoveryFailed(type, code)
            override fun onServiceFound(info: NsdServiceInfo) { if (!reported) { reported = true; Log.d("MoDiLanNsd", "candidate observed (unverified)") }; events.onServiceFound(info) }
            override fun onServiceLost(info: NsdServiceInfo) = events.onServiceLost(info)
        }
        try { synchronized(gate) { check(discovery == null); discovery = listener }; manager.discoverServices("_modi._udp.", NsdManager.PROTOCOL_DNS_SD, listener) }
        catch (error: Exception) { release(); throw error }
    }
    override fun stop(events: NsdManager.DiscoveryListener) = manager.stopServiceDiscovery(checkNotNull(synchronized(gate) { discovery }))
    @Suppress("DEPRECATION") // minSdk 29: one in flight; its terminal callback must drain before release
    override fun resolve(service: NsdServiceInfo, result: NsdManager.ResolveListener) {
        val release = retain()
        val query = NsdServiceInfo().apply {
            serviceName = service.serviceName
            serviceType = service.serviceType
        }
        try { manager.resolveService(query, object : NsdManager.ResolveListener {
            override fun onServiceResolved(info: NsdServiceInfo) { release(); Log.d("MoDiLanNsd", "resolution completed: IPv4=${info.host is java.net.Inet4Address}, type=${info.serviceType}"); result.onServiceResolved(info) }
            override fun onResolveFailed(info: NsdServiceInfo, code: Int) { release(); Log.d("MoDiLanNsd", "resolution failed: $code"); result.onResolveFailed(info, code) }
        }) } catch (error: Exception) { release(); throw error }
    }
    override fun register(service: NsdServiceInfo, events: NsdManager.RegistrationListener) {
        val release = retain()
        val listener = object : NsdManager.RegistrationListener {
            override fun onServiceRegistered(info: NsdServiceInfo) { Log.d("MoDiLanNsd", "advertisement registered"); events.onServiceRegistered(info) }
            override fun onServiceUnregistered(info: NsdServiceInfo) { release(); Log.d("MoDiLanNsd", "advertisement unregistered"); events.onServiceUnregistered(info) }
            override fun onRegistrationFailed(info: NsdServiceInfo, code: Int) { release(); events.onRegistrationFailed(info, code) }
            override fun onUnregistrationFailed(info: NsdServiceInfo, code: Int) = events.onUnregistrationFailed(info, code)
        }
        try { synchronized(gate) { check(registration == null); registration = listener }; manager.registerService(service, NsdManager.PROTOCOL_DNS_SD, listener) }
        catch (error: Exception) { release(); throw error }
    }
    override fun unregister(events: NsdManager.RegistrationListener) = manager.unregisterService(checkNotNull(synchronized(gate) { registration }))
}
