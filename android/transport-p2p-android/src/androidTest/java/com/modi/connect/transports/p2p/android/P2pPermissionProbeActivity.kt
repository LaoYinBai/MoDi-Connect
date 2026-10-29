package com.modi.connect.transports.p2p.android

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.widget.TextView

/** Test harness foreground/permission UI only, no product UI or radio commands. Consent remains manual. */
class P2pPermissionProbeActivity : Activity() {
    private val requiredPermission get() = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(TextView(this).apply { text = "NextCore P2P 系统只读探针\n\n请手动允许位置/附近设备权限。\n这里只读取系统 Group 状态，不创建、连接或删除 Group。"; textSize = 20f; setPadding(32, 64, 32, 32) })
        if (checkSelfPermission(requiredPermission) != PackageManager.PERMISSION_GRANTED)
            requestPermissions(if (Build.VERSION.SDK_INT >= 33) arrayOf(requiredPermission)
                else arrayOf(Manifest.permission.ACCESS_COARSE_LOCATION, Manifest.permission.ACCESS_FINE_LOCATION), 91)
    }
}
