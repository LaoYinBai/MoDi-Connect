package com.modi.connect.ui.hosting

import androidx.activity.ComponentActivity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.runtime.SideEffect
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.core.view.WindowCompat
import com.modi.connect.core.plugins.*
import com.modi.connect.ui.MoDiApp
import com.modi.connect.ui.android.*
import com.modi.connect.ui.contracts.IClientUiBackend
import com.modi.connect.ui.theme.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** Current visuals and interactions, behind the same public mount profile as replacement UIs. */
class OfficialAndroidUiPlugin : IAndroidUiPlugin {
    private val gate = Mutex()
    private var initialized = false
    private var releasing = false
    private var active: ComposeUiSurface? = null

    override suspend fun initialize(context: IPluginContext) = gate.withLock {
        check(!initialized && !releasing)
        context.resources.defer { release() }
        initialized = true
    }
    override suspend fun mount(backend: IClientUiBackend, platform: IAndroidUiPlatform): IAndroidUiSurface =
        withContext(Dispatchers.Main.immediate) {
            gate.withLock {
                check(initialized && !releasing) { "UI plugin is unavailable" }
                // A recreated Activity waits for the previous surface's real cleanup, including failures.
                active?.unmount()
                ComposeUiSurface {
                    val activity = LocalContext.current as ComponentActivity
                    ThemePreferenceProvider {
                        val dark = LocalThemeSelection.current.mode.isDark(isSystemInDarkTheme())
                        SideEffect {
                            WindowCompat.getInsetsController(activity.window, activity.window.decorView).apply {
                                isAppearanceLightStatusBars = !dark
                                isAppearanceLightNavigationBars = !dark
                            }
                        }
                        MoDiTheme(darkTheme = dark) {
                            Surface(Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
                                MoDiApp(backend, platform)
                            }
                        }
                    }
                }.also { active = it }
            }
        }
    override suspend fun release() = withContext(Dispatchers.Main.immediate) {
        gate.withLock { releasing = true; active?.unmount(); Unit }
    }
    companion object {
        val declaration get() = PluginManifest(
            PluginId.parse("builtin.ui.compose"), "modi.core", "0.1.0", "^0.1.6",
            roles = listOf(PluginRole.Ui),
            providedCapabilities = listOf(CapabilityId.parse("ui.compose")),
        )
    }
}
