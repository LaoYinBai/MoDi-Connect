package com.modi.connect.ui

import com.modi.connect.platform.ui.UiHostComposition
import com.modi.connect.ui.android.AndroidUiPluginRegistration
import com.modi.connect.ui.android.*
import com.modi.connect.ui.contracts.IClientUiBackend
import com.modi.connect.core.plugins.IPluginContext
import java.lang.reflect.Proxy
import community.example.modi.ui.AlternateAndroidUiPlugin
import kotlinx.coroutines.*
import kotlinx.coroutines.test.*
import org.junit.Assert.*
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class UiHostSelectionTest {
    @Test fun `selected frontend calls only public backend and platform ports then detaches`() = runBlocking {
        Dispatchers.setMain(Dispatchers.Unconfined)
        try {
            var volumeCalls = 0
            val backend = Proxy.newProxyInstance(javaClass.classLoader, arrayOf(IClientUiBackend::class.java)) { _, method, _ ->
                check(method.name == "setStreamVolume"); volumeCalls++; 0.5f
            } as IClientUiBackend
            val platform = Proxy.newProxyInstance(javaClass.classLoader, arrayOf(IAndroidUiPlatform::class.java)) { _, method, _ ->
                check(method.name == "getProductVersion"); "1.0.8"
            } as IAndroidUiPlatform
            var initialized = false
            var detached = false
            val root = object : IAndroidUiPlugin {
                override suspend fun initialize(context: IPluginContext) { initialized = true; context.resources.defer { release() } }
                override suspend fun release() { detached = true }
                override suspend fun mount(b: IClientUiBackend, p: IAndroidUiPlatform): IAndroidUiSurface {
                    check(initialized); assertEquals("1.0.8", p.productVersion)
                    b.setStreamVolume(0.5f)
                    return object : IAndroidUiSurface {
                        @androidx.compose.runtime.Composable override fun Content() = Unit
                        override suspend fun unmount() { detached = true }
                    }
                }
            }
            val host = UiHostComposition(AndroidUiPluginRegistration(AlternateAndroidUiPlugin.declaration) { root })
            host.mount(backend, platform).unmount()
            assertTrue(detached)
            backend.setStreamVolume(0.6f)
            assertEquals(2, volumeCalls)
            host.shutdown()
        } finally { Dispatchers.resetMain() }
    }

    @Test fun `selected public UI root activates without official UI or backend creation`() = runBlocking {
        Dispatchers.setMain(Dispatchers.Unconfined)
        try {
            var created = 0
            val host = UiHostComposition(AndroidUiPluginRegistration(AlternateAndroidUiPlugin.declaration) {
                created++; AlternateAndroidUiPlugin()
            })
            assertEquals(0, created)
            host.initializeSelectedUi()
            assertEquals(1, created)
            host.initializeSelectedUi()
            assertEquals(1, created)
            host.shutdown()
        } finally { Dispatchers.resetMain() }
    }
}
