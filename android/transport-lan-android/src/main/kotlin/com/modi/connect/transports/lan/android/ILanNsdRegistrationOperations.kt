package com.modi.connect.transports.lan.android

import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo

/** Android-only DNS-SD registration capability, not a portable SDK or a peer identity operation. */
interface ILanNsdRegistrationOperations {
    fun register(service: NsdServiceInfo, events: NsdManager.RegistrationListener)
    fun unregister(events: NsdManager.RegistrationListener)
}
