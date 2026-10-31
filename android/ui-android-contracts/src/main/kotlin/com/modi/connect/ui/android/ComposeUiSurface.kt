package com.modi.connect.ui.android

import androidx.compose.runtime.*
import com.modi.connect.ui.contracts.UiSurfaceLifetime
import kotlinx.coroutines.*

/** Shared ownership helper for official and replacement UI implementations, not native code isolation. */
class ComposeUiSurface(private val render: @Composable () -> Unit) : IAndroidUiSurface {
    private val lifetime = UiSurfaceLifetime(Dispatchers.Main.immediate)
    val isStopped: Boolean get() = lifetime.isStopped
    @Composable override fun Content() {
        val visible by lifetime.visible.collectAsState()
        if (visible) {
            DisposableEffect(this) {
                lifetime.attach()
                onDispose { lifetime.detach() }
            }
            CompositionLocalProvider(LocalUiSurfaceLifetime provides lifetime) { render() }
        }
    }
    override suspend fun unmount() = withContext(Dispatchers.Main.immediate) { lifetime.stop() }
}

/** UI-owned work/resources only. Never register backend shutdown or shared transport cleanup here. */
val LocalUiSurfaceLifetime = staticCompositionLocalOf<UiSurfaceLifetime> {
    error("Render inside a managed IAndroidUiSurface")
}

@Composable fun rememberUiCoroutineScope(): CoroutineScope {
    val scope = rememberCoroutineScope()
    val lifetime = LocalUiSurfaceLifetime.current
    DisposableEffect(scope, lifetime) {
        lifetime.track(checkNotNull(scope.coroutineContext[Job]))
        onDispose { /* Compose cancels its scope; lifetime waits for its actual completion. */ }
    }
    return scope
}
