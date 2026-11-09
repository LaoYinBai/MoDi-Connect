package com.modi.connect.platform.runtime

import android.content.Context
import com.modi.connect.runtime.HostPluginDefinition
import com.modi.connect.ui.android.*
import com.modi.connect.ui.hosting.OfficialAndroidUiPlugin
import com.modi.connect.platform.ui.AndroidUiPlatform
import kotlinx.coroutines.*
import java.io.File

/** Thin OS bootstrap only. Actual state/tasks belong to the sole product Host and its plugins. */
internal class AndroidApplicationComposition(context: Context,
    private val uiRegistration: AndroidUiPluginRegistration = AndroidUiPluginRegistration(OfficialAndroidUiPlugin.declaration, ::OfficialAndroidUiPlugin),
    private val createProduct: suspend (Context, File, List<HostPluginDefinition>) -> NextCoreProductComposition = { app, profile, definitions -> NextCoreProductComposition.open(app, profile, definitions) }) {
    private val app = context.applicationContext
    private val lifetime = SupervisorJob()
    private val gate = Any(); private var closing = false
    @Volatile private var product: NextCoreProductComposition? = null
    @Volatile private var ui: IAndroidUiPlugin? = null
    val backend = NextCoreAndroidClient(app) { checkNotNull(product) { "Product bootstrap has not completed" } }
    val platform: IAndroidUiPlatform = AndroidUiPlatform(app, backend)
    private val bootstrap = CoroutineScope(lifetime + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
        currentCoroutineContext().ensureActive()
        check(!synchronized(gate) { closing })
        val root = createProduct(app, File(app.filesDir, "client-profile"), listOf(
            HostPluginDefinition(NextCoreAndroidClient.declaration, { backend }),
            HostPluginDefinition(uiRegistration.manifest, { uiRegistration.create().also { ui = it } })))
        product = root
        try {
            currentCoroutineContext().ensureActive()
            check(!synchronized(gate) { closing })
            root.initialize()
        } finally {
            if (synchronized(gate) { closing } || !currentCoroutineContext().isActive)
                withContext(NonCancellable) { root.shutdown() }
        }
    }
    fun start() { bootstrap.start() }
    suspend fun mount(): IAndroidUiSurface { bootstrap.await(); return checkNotNull(ui).mount(backend, platform) }
    suspend fun shutdown() {
        synchronized(gate) { closing = true }
        bootstrap.cancel()
        product?.shutdown()
        bootstrap.join() // The late-open finally also closes any product not observed above.
        product?.shutdown() // Surface retained cleanup failures instead of discarding them with cancellation.
        lifetime.complete(); lifetime.join()
    }
}
