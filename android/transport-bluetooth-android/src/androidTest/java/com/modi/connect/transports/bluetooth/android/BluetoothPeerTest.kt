package com.modi.connect.transports.bluetooth.android

import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import com.modi.connect.transports.bluetooth.BluetoothConnector
import com.modi.connect.transports.bluetooth.BluetoothTransportPlugin
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test

/** Opt-in explicitly selected paired PC only. Fixed raw vector, no application protocol. */
class BluetoothPeerTest {
    @Test fun known_paired_pc_raw_stream(): Unit = runBlocking {
        val args = InstrumentationRegistry.getArguments(); val address = args.getString("confirmedPcAddress")
        assumeTrue(address != null)
        val service = args.getString("fixtureService") ?: error("Fixture UUID required")
        val plugin = BluetoothTransportPlugin(BluetoothConnector(AndroidBluetoothSocketFactory(InstrumentationRegistry.getInstrumentation().context)))
        val host = PluginRuntimeHost(emptyList()); host.registerExternal(HostPluginDefinition(BluetoothTransportPlugin.declaration, { plugin })); host.initialize()
        var wire: ITransportConnection? = null
        try {
        val connected = withTimeout(30000) { plugin.connect(TransportConnectRequest(PeerId.parse("fixture.confirmed-pc"),
            TransportEndpoint.parse("rfcomm://$address/$service"), ConnectionIntent.ExplicitTarget, ExecutionGeneration.from(1))) }
        wire = connected
            withTimeout(30000) {
                val read = async { var count = 0; connected.receive().takeWhile { bytes ->
                    for (value in bytes) { assertTrue(count < 131072); assertEquals((count % 251).toByte(), value); count++ }
                    count < 131072
                }.collect(); assertEquals(131072, count) }
                for (offset in 0 until 131072 step 16384) connected.send(ByteArray(16384) { ((offset + it) % 251).toByte() })
                read.await()
            }
        } finally { host.shutdown() }
        assertEquals(TransportConnectionState.Closed, wire!!.state)
    }
}
