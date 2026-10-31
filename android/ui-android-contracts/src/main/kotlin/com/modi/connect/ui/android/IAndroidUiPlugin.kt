package com.modi.connect.ui.android

import androidx.compose.runtime.Composable
import com.modi.connect.core.plugins.IPlugin
import com.modi.connect.ui.contracts.IClientUiBackend

/** Bundled/platform UI entry. The generic SDK has no Compose/Activity dependency. */
interface IAndroidUiPlugin : IPlugin {
    suspend fun mount(backend: IClientUiBackend, platform: IAndroidUiPlatform): IAndroidUiSurface
}

/** One composition, one ownership scope. All calls/rendering belong on the main dispatcher. */
interface IAndroidUiSurface {
    @Composable fun Content()
    /** Hides this surface and waits for disposal and actual owned cleanup, never backend shutdown. */
    suspend fun unmount()
}
