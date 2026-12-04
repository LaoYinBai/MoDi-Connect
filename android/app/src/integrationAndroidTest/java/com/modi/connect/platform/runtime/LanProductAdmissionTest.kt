package com.modi.connect.platform.runtime

import android.util.Log
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.BuildConfig
import com.modi.connect.core.protocols.ProtocolSessionPhase
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File

class LanProductAdmissionTest {
    @Test
    fun dialsWindowsInvitationAndObservesClosure(): Unit = runBlocking {
        assumeTrue(BuildConfig.PROTOCOL_INTEGRATION)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val workspace = File(context.cacheDir, "lan-product-admission")
        check(workspace.mkdir())
        var profileReleased = false
        try {
            val core = NextCoreProductComposition.open(context, File(workspace, "profile"))
            var primaryFailure: Throwable? = null
            try {
                core.initialize()
                val invitation = File(workspace, "presentation")
                withTimeout(30_000) { while (!invitation.exists()) delay(20) }
                val presentation = invitation.readText().trimEnd()
                check(invitation.delete())
                val commands = core.peerConnections
                val target = commands.readInvitation(presentation)
                val endpoint = target.endpoints.single { it.provider.value == "transport.lan" }
                Log.i("MoDiLanProbe", "Confirmed LAN invitation endpoint")
                val session = commands.connectInvitation(presentation, endpoint)
                Log.i("MoDiLanProbe", "Android LAN connection returned")
                check(session.phase == ProtocolSessionPhase.Authenticated)
                check(File(workspace, "authenticated").createNewFile())
                Log.i("MoDiLanProbe", "Android LAN authenticated marker written; closing idle UDP session")
                check(commands.closeIdleSession(session.binding.sessionId))
                check(commands.getSessions().none { it.phase == ProtocolSessionPhase.Authenticated })
                Log.i("MoDiLanProbe", "Android LAN Session cleanup completed")
            } catch (error: Throwable) {
                primaryFailure = error
                Log.e("MoDiLanProbe", "LAN connection or close failed", error)
                throw error
            } finally {
                try {
                    withTimeout(20_000) { core.shutdown() }
                    profileReleased = true
                } catch (cleanup: Throwable) {
                    primaryFailure?.addSuppressed(cleanup) ?: throw cleanup
                }
            }
        } finally {
            if (profileReleased) check(workspace.deleteRecursively())
        }
    }
}
