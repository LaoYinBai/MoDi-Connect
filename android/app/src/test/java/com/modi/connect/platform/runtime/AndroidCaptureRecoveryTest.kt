package com.modi.connect.platform.runtime

import com.modi.connect.audio.platform.MuteReconcileResult
import com.modi.connect.runtime.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class AndroidCaptureRecoveryTest {
    @Test fun `actual capture owner reconciles crash mute before allowing new capture work`() = runBlocking {
        var reconciliations = 0
        val plugin = AndroidCaptureOwnerPlugin(null, { error("No active business is needed for cold recovery") }, { reconciliations++; MuteReconcileResult.FAILED })
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(AndroidCaptureOwnerPlugin.declaration, { plugin })))
        try { host.initialize(); assertEquals(1, reconciliations); assertTrue(plugin.muteRecoveryPending) } finally { host.shutdown() }
    }
}
