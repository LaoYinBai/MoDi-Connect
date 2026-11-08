package com.modi.connect

import android.app.Application
import com.modi.connect.platform.lifecycle.ApplicationBackendOwner
import com.modi.connect.platform.runtime.AndroidApplicationComposition
import com.modi.connect.ui.android.IAndroidUiPlatform
import com.modi.connect.ui.contracts.IClientUiBackend

/** Process owns one NextCore product; Activity/Compose borrows its public UI profile.
 * Process death is not a clean-shutdown claim and UI recreation never recreates the backend. */
class MoDiApplication : Application() {
    private val owner = ApplicationBackendOwner({ AndroidApplicationComposition(this) }, { it.start() }, { it.shutdown() })
    val uiBackend: IClientUiBackend get() = owner.get().backend
    val uiPlatform: IAndroidUiPlatform get() = owner.get().platform
    suspend fun mountUi() = owner.get().mount()
}
