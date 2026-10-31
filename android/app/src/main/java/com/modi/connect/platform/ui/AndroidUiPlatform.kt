package com.modi.connect.platform.ui

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionManager
import androidx.core.content.ContextCompat
import com.modi.connect.MediaProjectionService
import com.modi.connect.ui.android.IAndroidUiPlatform
import com.modi.connect.ui.android.ProjectionUiRequest
import com.modi.connect.ui.runtime.LinkStartRequest
import com.modi.connect.ui.runtime.MoDiRuntime

/** Native permission/foreground bridge for the compatibility backend, not a new wire authorization. */
internal class AndroidUiPlatform(private val context: Context, private val backend: MoDiRuntime) : IAndroidUiPlatform {
    private val requests = ProjectionRequestRegistry<ProjectionUiRequest>()
    @Suppress("DEPRECATION")
    override val productVersion: String get() = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "未知版本"
    @Synchronized override fun createProjectionRequest(target: LinkStartRequest): ProjectionUiRequest {
        check(target == backend.currentStartRequest()) { "Capture target changed" }
        check(!requests.hasPending()) { "A capture permission request is already pending" }
        val manager = context.getSystemService(MediaProjectionManager::class.java)
        val request = ProjectionUiRequest(manager.createScreenCaptureIntent())
        ContextCompat.startForegroundService(context, Intent(context, MediaProjectionService::class.java))
        requests.register(request, target); return request
    }
    @Synchronized override fun completeProjectionRequest(request: ProjectionUiRequest, resultCode: Int, data: Intent?): Boolean {
        val target = requests.take(request) ?: return false
        if (target != backend.currentStartRequest() || resultCode != Activity.RESULT_OK || data == null) {
            stopOwnPreparation(); return false
        }
        // Consume before the native call: an exception cannot make the same consent reusable.
        try {
            val projection = context.getSystemService(MediaProjectionManager::class.java).getMediaProjection(resultCode, data)
            if (projection == null) {
                stopOwnPreparation()
                return false
            }
            backend.setMediaProjection(projection); return true
        } catch (error: Exception) {
            stopOwnPreparation()
            throw error
        }
    }
    @Synchronized override fun cancelProjectionRequest(request: ProjectionUiRequest) {
        if (requests.cancel(request)) stopOwnPreparation()
    }
    private fun stopOwnPreparation() { if (!backend.hasMediaProjection) context.stopService(Intent(context, MediaProjectionService::class.java)) }
    override fun openKeepAliveSettings() = backend.openKeepAliveSettings()
    override fun shareDiagnostics() = backend.shareDiagnostics()
}
