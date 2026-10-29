package com.modi.connect.pluginhosting

import android.os.Bundle
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.transports.TransportConnectionState
import com.modi.connect.runtime.*
import com.modi.connect.transports.usb.UsbTransportPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.net.*

/** Opt-in raw USB fixture: no HELLO, identity, protocol framing or production state. */
@RunWith(AndroidJUnit4::class)
class UsbRawRuntimeTest {
    @Test fun explicit_adb_stream_roundtrip_and_owned_cleanup(): Unit = runBlocking {
        assumeTrue(InstrumentationRegistry.getArguments().getString("usbPeerProbe") == "true")
        val plugin = UsbTransportPlugin(0); val host = PluginRuntimeHost(emptyList())
        host.registerExternal(HostPluginDefinition(UsbTransportPlugin.declaration, { plugin })); host.initialize()
        val port = plugin.listeningPort!!
        try {
            InstrumentationRegistry.getInstrumentation().sendStatus(2, Bundle().apply { putString("usbPort", port.toString()) })
            withTimeout(60000) {
                val wire = plugin.accept().first(); var offset = 0
                wire.receive().collect { chunk ->
                    for (byte in chunk) { assertEquals((offset % 251).toByte(), byte); offset++ }
                    assertTrue(offset <= 524288); wire.send(chunk)
                }
                assertEquals(524288, offset); wire.close(); assertEquals(TransportConnectionState.Closed, wire.state)
            }
        } finally { host.shutdown() }
        withContext(Dispatchers.IO) { ServerSocket(port, 1, InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))).close() }
        assertTrue(runCatching { plugin.accept().first() }.isFailure)
    }
}
