package com.modi.connect.platform.ui

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.media.projection.MediaProjectionManager
import com.modi.connect.platform.runtime.NextCoreAndroidClient
import com.modi.connect.audio.platform.ProjectionPermissionRequest
import com.modi.connect.core.plugins.BusinessInstanceRequest
import com.modi.connect.ui.android.*
import com.modi.connect.ui.runtime.LinkStartRequest
import java.util.IdentityHashMap

/** UI launches consent only. Capture owner starts FGS and acquires projection after exact consent. */
internal class AndroidUiPlatform(private val context: Context, private val backend: NextCoreAndroidClient) : IAndroidUiPlatform {
    private data class Pending(val target: LinkStartRequest, val business: BusinessInstanceRequest, val permission: ProjectionPermissionRequest)
    private val pending = IdentityHashMap<ProjectionUiRequest, Pending>()
    @Suppress("DEPRECATION")
    override val productVersion: String get() = context.packageManager.getPackageInfo(context.packageName, 0).versionName ?: "未知版本"
    @Synchronized override fun createProjectionRequest(target: LinkStartRequest): ProjectionUiRequest {
        check(pending.isEmpty()) { "A capture permission request is already pending" }
        val business = backend.preparedRequest(target)
        val permission = backendProjection(business)
        val request = ProjectionUiRequest(context.getSystemService(MediaProjectionManager::class.java).createScreenCaptureIntent())
        pending[request] = Pending(target, business, permission)
        return request
    }
    private fun backendProjection(request: BusinessInstanceRequest) = backend.createProjectionRequest(request)
    @Synchronized override fun completeProjectionRequest(request: ProjectionUiRequest, resultCode: Int, data: Intent?): Boolean {
        val call = pending.remove(request) ?: return false
        if (resultCode != Activity.RESULT_OK || data == null || call.target != backend.currentStartRequest()) {
            backend.cancelPreparedProjection(call.target, call.business, "已取消系统音频授权"); return false
        }
        backend.acceptProjection(call.target, call.business, call.permission, resultCode, data)
        return true
    }
    @Synchronized override fun cancelProjectionRequest(request: ProjectionUiRequest) {
        pending.remove(request)?.let { backend.cancelPreparedProjection(it.target, it.business, "已取消系统音频授权") }
    }
    override fun openKeepAliveSettings(): String = if (com.modi.connect.ui.settings.BatteryOptimizationController(context).openOemSettings()) "已打开后台运行设置" else "请在系统设置中允许墨堤后台运行"
    override fun shareDiagnostics() {
        val intent = Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_SUBJECT, "墨堤诊断信息").putExtra(Intent.EXTRA_TEXT, backend.diagnosticsText())
        context.startActivity(Intent.createChooser(intent, "导出诊断信息").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
    }
}
