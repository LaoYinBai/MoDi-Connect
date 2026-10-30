package com.modi.connect.transports.bluetooth.android

import android.Manifest
import android.content.pm.PackageManager
import android.os.Build
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Test

class BluetoothPermissionTest {
    @Test fun system_connect_permission_is_manually_granted() {
        if (Build.VERSION.SDK_INT >= 31) assertEquals("System permission requires manual consent", PackageManager.PERMISSION_GRANTED,
            InstrumentationRegistry.getInstrumentation().context.checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT))
    }
}
