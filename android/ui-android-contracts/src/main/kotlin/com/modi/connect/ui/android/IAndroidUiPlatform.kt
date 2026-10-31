package com.modi.connect.ui.android

import android.content.Intent
import com.modi.connect.ui.runtime.LinkStartRequest

/** Explicit Android platform integration, separate from generic SDK/backend authority.
 * UI launches the system dialog; the host validates correlation and owns FGS/native projection.
 */
interface IAndroidUiPlatform {
    val productVersion: String
    fun createProjectionRequest(target: LinkStartRequest): ProjectionUiRequest
    fun completeProjectionRequest(request: ProjectionUiRequest, resultCode: Int, data: Intent?): Boolean
    fun cancelProjectionRequest(request: ProjectionUiRequest)
    fun openKeepAliveSettings(): String
    fun shareDiagnostics()
}

/** Carry the exact host-issued object through ActivityResult; never reconstruct/replay a result. */
class ProjectionUiRequest(val intent: Intent)
