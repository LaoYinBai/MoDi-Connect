package com.modi.connect.transports.bluetooth.android

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.widget.TextView

/** Standalone probe consent UI; never pairs/connects or changes adapter state. */
class BluetoothPermissionActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(TextView(this).apply { text = "NextCore 蓝牙探针\n\n请手动允许附近设备权限。\n仅测试已确认、已配对的电脑，不扫描/配对附近手机。"; textSize = 20f; setPadding(32, 64, 32, 32) })
        if (Build.VERSION.SDK_INT >= 31 && checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(arrayOf(Manifest.permission.BLUETOOTH_CONNECT), 92)
    }
}
