package com.modi.connect.transports.bluetooth.android

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.*
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import com.modi.connect.transports.bluetooth.*
import java.io.IOException
import java.util.UUID

class AndroidBluetoothSocketFactory(context: Context) : IBluetoothSocketFactory {
    private val context = context.applicationContext
    @SuppressLint("MissingPermission")
    override fun create(address: String, service: UUID): IBluetoothSocket {
        if (Build.VERSION.SDK_INT >= 31 && context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)
            throw SecurityException("System Bluetooth connect permission required")
        val adapter = context.getSystemService(BluetoothManager::class.java)?.adapter ?: throw IOException("Bluetooth adapter unavailable")
        if (!adapter.isEnabled) throw IOException("Bluetooth adapter disabled")
        val device = adapter.getRemoteDevice(address)
        if (device.bondState != BluetoothDevice.BOND_BONDED) throw SecurityException("Explicit target must already be paired")
        val owned = device.createInsecureRfcommSocketToServiceRecord(service)
        return object : IBluetoothSocket {
            override val input get() = owned.inputStream
            override val output get() = owned.outputStream
            override fun connect() = owned.connect()
            override fun close() = owned.close()
        }
    }
}
