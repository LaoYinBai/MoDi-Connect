package com.modi.connect

import android.app.Application
import com.modi.connect.platform.lifecycle.ApplicationBackendOwner
import com.modi.connect.platform.ui.AndroidUiPlatform
import com.modi.connect.platform.ui.UiHostComposition
import com.modi.connect.ui.android.IAndroidUiPlatform
import com.modi.connect.ui.contracts.IClientUiBackend
import com.modi.connect.ui.runtime.MoDiRuntime
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** Process owns backend; Activity/Compose borrows it. Android process death is not a clean-shutdown claim.
 * Existing services/cold-start recovery retain their platform responsibilities.
 */
class MoDiApplication : Application() {
    private val owner = ApplicationBackendOwner({ MoDiRuntime(this) }, { it.start() }, { runtime ->
        withContext(Dispatchers.Main.immediate) { runtime.close().join() }
    })
    val uiBackend: IClientUiBackend get() = owner.get()
    val uiPlatform: IAndroidUiPlatform by lazy { AndroidUiPlatform(applicationContext, owner.get()) }
    private val uiHost by lazy { UiHostComposition() }
    suspend fun mountUi() = uiHost.mount(uiBackend, uiPlatform)
}
