package community.example.modi.ui

import androidx.compose.material3.Button
import androidx.compose.material3.Text
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import com.modi.connect.core.plugins.*
import com.modi.connect.ui.android.*
import com.modi.connect.ui.contracts.IClientUiBackend
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/** Independent, bundled example using only the public SDK/platform profile. */
class AlternateAndroidUiPlugin : IAndroidUiPlugin {
    private val gate = Mutex()
    private var ready = false
    private var active: ComposeUiSurface? = null
    override suspend fun initialize(context: IPluginContext) = gate.withLock {
        check(!ready)
        context.resources.defer { release() }
        ready = true
    }
    override suspend fun mount(backend: IClientUiBackend, platform: IAndroidUiPlatform): IAndroidUiSurface =
        withContext(Dispatchers.Main.immediate) {
            gate.withLock {
                check(ready)
                active?.unmount()
                ComposeUiSurface {
                    val state by backend.audioStates.collectAsState()
                    Text(state.statusMessage)
                    Button(onClick = { backend.setStreamVolume(0.5f) }) { Text("50%") }
                }.also { active = it }
            }
        }
    override suspend fun release() = withContext(Dispatchers.Main.immediate) {
        gate.withLock { ready = false; active?.unmount(); Unit }
    }
    companion object {
        val declaration get() = PluginManifest(
            PluginId.parse("example.ui.compose"), "example.community", "0.1.0", "^0.1.6",
            roles = listOf(PluginRole.Ui), providedCapabilities = listOf(CapabilityId.parse("ui.compose")),
        )
    }
}
