package com.modi.connect.platform.ui

import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.runtime.PluginRuntimeHost
import com.modi.connect.ui.android.IAndroidUiPlatform
import com.modi.connect.ui.android.IAndroidUiPlugin
import com.modi.connect.ui.android.IAndroidUiSurface
import com.modi.connect.ui.android.AndroidUiPluginRegistration
import com.modi.connect.ui.contracts.IClientUiBackend
import com.modi.connect.ui.hosting.OfficialAndroidUiPlugin

/** Platform composition chooses a UI; generic Runtime never imports a UI implementation. */
internal class UiHostComposition(private val registration: AndroidUiPluginRegistration =
    AndroidUiPluginRegistration(OfficialAndroidUiPlugin.declaration, ::OfficialAndroidUiPlugin)) {
    @Volatile private var plugin: IAndroidUiPlugin? = null
    private val host = PluginRuntimeHost(emptyList()).also {
        it.registerExternal(HostPluginDefinition(registration.manifest, {
            registration.create().also { created -> plugin = created }
        }))
    }
    suspend fun mount(backend: IClientUiBackend, platform: IAndroidUiPlatform): IAndroidUiSurface {
        initializeSelectedUi()
        return checkNotNull(plugin).mount(backend, platform)
    }
    internal suspend fun initializeSelectedUi() {
        host.initialize()
        host.activateExternal(registration.manifest.id)
    }
    suspend fun shutdown() = host.shutdown()
}
