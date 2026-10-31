package com.modi.connect.platform.ui

import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.ui.android.IAndroidUiPlatform
import com.modi.connect.ui.android.IAndroidUiPlugin
import com.modi.connect.ui.android.IAndroidUiSurface
import com.modi.connect.ui.contracts.IClientUiBackend
import com.modi.connect.ui.hosting.OfficialAndroidUiPlugin

/** Platform composition chooses a UI; generic Runtime never imports a UI implementation. */
internal class UiHostComposition {
    @Volatile private var plugin: IAndroidUiPlugin? = null
    private val host = PluginRuntimeHost(emptyList()).also {
        it.registerExternal(HostPluginDefinition(OfficialAndroidUiPlugin.declaration, {
            OfficialAndroidUiPlugin().also { created -> plugin = created }
        }))
    }
    suspend fun mount(backend: IClientUiBackend, platform: IAndroidUiPlatform): IAndroidUiSurface {
        host.initialize()
        host.activateExternal(OfficialAndroidUiPlugin.declaration.id)
        return checkNotNull(plugin).mount(backend, platform)
    }
    suspend fun shutdown() = host.shutdown()
}
