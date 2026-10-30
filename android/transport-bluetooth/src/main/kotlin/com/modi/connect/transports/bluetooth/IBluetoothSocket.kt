package com.modi.connect.transports.bluetooth

import java.io.*
import java.util.UUID

/** Platform port only. Closing this owned socket must interrupt connect and stream I/O. */
interface IBluetoothSocket : Closeable {
    val input: InputStream
    val output: OutputStream
    fun connect()
}
fun interface IBluetoothSocketFactory { fun create(address: String, service: UUID): IBluetoothSocket }
