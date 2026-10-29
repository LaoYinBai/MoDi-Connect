package com.modi.connect.transports.lan.android

import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo

/** Platform-only port. Not part of the portable plugin SDK or available to business plugins. */
interface ILanNsdOperations {
    fun discover(events: NsdManager.DiscoveryListener)
    fun stop(events: NsdManager.DiscoveryListener)
    fun resolve(service: NsdServiceInfo, result: NsdManager.ResolveListener)
}
