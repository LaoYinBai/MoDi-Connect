package com.modi.connect.platform.runtime

import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.BuildConfig
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.ChannelProperty
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.BusinessInstanceId
import com.modi.connect.core.plugins.BusinessInstanceRequest
import com.modi.connect.core.plugins.BusinessScope
import com.modi.connect.core.plugins.ExecutionGeneration
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.runtime.OwnedResourceScope
import kotlinx.coroutines.flow.first
import com.modi.connect.core.protocols.ProtocolSessionPhase
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File

class UsbProductAdmissionTest {
    private fun trace(step: String) { android.util.Log.i("MoDiUsbProbe", step) }
    @Test
    fun acceptsWindowsInvitationConnectionAndClosesIt() = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "usb-product-admission")
        check(workspace.mkdir())
        var profileReleased = false
        try {
            val core = NextCoreProductComposition.open(context, File(workspace, "profile"))
            try {
                core.initialize()
                val usb = TransportProviderId.parse("transport.usb")
                val connections = core.peerConnections
                val listener = launch { connections.listen(usb) }
                try {
                    val invitation = connections.createInvitation(listOf(usb))
                    try {
                        File(workspace, "presentation.pending").apply {
                            writeText(invitation.document.presentation)
                            check(renameTo(File(workspace, "presentation")))
                        }
                        val session = withTimeout(90_000) {
                            while (connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated }) delay(20)
                            connections.getSessions().single { it.phase == ProtocolSessionPhase.Authenticated }
                        }
                        withTimeout(40_000) {
                            while (!File(workspace, "receiver-ready").exists()) delay(20)
                            val active = core.sessionControl.findAuthenticatedSession(session.binding.sessionId)
                            val owner = core.host.snapshots.single {
                                it.id == com.modi.connect.plugins.audio.AudioPlugin.declaration.id
                            }.instanceId
                            val request = BusinessInstanceRequest(BusinessInstanceId.new(),
                                BusinessScope.forPeer(session.binding.expectedPeer), ExecutionGeneration.from(1))
                            val scope = OwnedResourceScope()
                            try {
                                val lane = active.openChannel(owner, request, ChannelId.parse("audio/primary"),
                                    CapabilityId.parse("business.audio.send"), ChannelFlowDirection.SendOnly, scope)
                                lane.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("audio.route", "1"))))
                                val ack = lane.watchPeerProperties().first()
                                check(ack.values == listOf(ChannelProperty("audio.route-ack", "1")))
                                repeat(10) {
                                    lane.send(byteArrayOf(0xf8.toByte(), 0xff.toByte(), 0xfe.toByte()))
                                    delay(20)
                                }
                                // The Windows receiver closes after verifying the leased payload.
                                lane.watchPeerProperties().collect {}
                            } finally { scope.stop() }
                        }
                        trace("Android audio route, payload and Channel release completed")
                        check(File(workspace, "authenticated").createNewFile())
                        withTimeout(30_000) {
                            while (connections.getSessions().any {
                                it.binding.sessionId == session.binding.sessionId &&
                                    it.phase == ProtocolSessionPhase.Authenticated
                            }) delay(20)
                        }
                        trace("Android observed remote Session closure")
                        check(connections.closeIdleSession(session.binding.sessionId))
                        trace("Android Session cleanup completed")
                        check(connections.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                    } finally {
                        trace("Closing Android invitation")
                        invitation.close()
                    }
                } finally {
                    trace("Stopping Android listener")
                    listener.cancelAndJoin()
                }
            } finally {
                trace("Stopping Android product host")
                val diagnosis = launch(kotlinx.coroutines.Dispatchers.IO) {
                    delay(4_000)
                    trace("Host shutdown pending: " + core.host.snapshots.joinToString { "${it.id.value}=${it.state}" })
                    core.nativeLan?.let { lan ->
                        trace("LAN shutdown pending: discovery=${lan.discoveryState}, advertisement=${lan.advertisementState}")
                    }
                }
                try {
                    withTimeout(20_000) { core.shutdown() }
                    profileReleased = true
                } finally { diagnosis.cancelAndJoin() }
                trace("Android product host stopped")
            }
        } finally {
            if (profileReleased) check(workspace.deleteRecursively())
        }
    }
}
