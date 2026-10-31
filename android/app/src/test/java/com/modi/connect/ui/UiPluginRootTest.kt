package com.modi.connect.ui

import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.runtime.PluginRuntimeState
import com.modi.connect.ui.android.IAndroidUiPlugin
import com.modi.connect.ui.hosting.OfficialAndroidUiPlugin
import community.example.modi.ui.AlternateAndroidUiPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.test.*
import org.junit.Assert.*
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class UiPluginRootTest {
    @Test fun `official and independent UI roots initialize without an Activity or backend and release through generic host`() = runBlocking {
        Dispatchers.setMain(Dispatchers.Unconfined)
        try {
            val roots: List<Pair<com.modi.connect.core.plugins.PluginManifest, IAndroidUiPlugin>> = listOf(
                OfficialAndroidUiPlugin.declaration to OfficialAndroidUiPlugin(),
                AlternateAndroidUiPlugin.declaration to AlternateAndroidUiPlugin(),
            )
            for ((declaration, root) in roots) {
                val host = PluginRuntimeHost(emptyList())
                host.registerExternal(HostPluginDefinition(declaration, { root }))
                host.initialize(); assertTrue(host.coreBootstrapSucceeded)
                host.activateExternal(declaration.id)
                assertEquals(PluginRuntimeState.Initialized, host.snapshots.single().state)
                host.shutdown()
                assertEquals(PluginRuntimeState.Released, host.snapshots.single().state)
            }
        } finally { Dispatchers.resetMain() }
    }
}
