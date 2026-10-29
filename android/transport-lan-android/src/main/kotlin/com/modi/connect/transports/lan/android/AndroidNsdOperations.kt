package com.modi.connect.transports.lan.android

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo

/** Uses only the public Android framework. No Activity, legacy factory, socket probe or pairing. */
internal class AndroidNsdOperations(context: Context) : ILanNsdOperations {
    private val manager = context.getSystemService(NsdManager::class.java)
    override fun discover(events: NsdManager.DiscoveryListener) = manager.discoverServices("_modi._udp.", NsdManager.PROTOCOL_DNS_SD, events)
    override fun stop(events: NsdManager.DiscoveryListener) = manager.stopServiceDiscovery(events)
    @Suppress("DEPRECATION") // minSdk 29: one in flight; its terminal callback must drain before release
    override fun resolve(service: NsdServiceInfo, result: NsdManager.ResolveListener) = manager.resolveService(service, result)
}
