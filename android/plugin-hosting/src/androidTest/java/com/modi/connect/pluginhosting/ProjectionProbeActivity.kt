package com.modi.connect.pluginhosting

import android.app.Activity
import android.content.*
import android.media.projection.MediaProjectionManager
import android.os.*
import android.widget.TextView

/** Standalone consent bridge. Never automates system consent or starts capture/readers. */
class ProjectionProbeActivity : Activity() {
    private var service: ProjectionProbeService? = null
    private var bound = false
    private var requested = false
    private var requestOwner: String? = null
    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            val current = (binder as ProjectionProbeService.LocalBinder).service; service = current
            val owner = current.request.owner.value.toString()
            if (requestOwner != null && requestOwner != owner) { finish(); return }
            requestOwner = owner
            if (!requested) {
                requested = true
                startActivityForResult(getSystemService(MediaProjectionManager::class.java).createScreenCaptureIntent(), 94)
            }
        }
        override fun onServiceDisconnected(name: ComponentName) { service = null }
    }
    override fun onCreate(state: Bundle?) {
        super.onCreate(state); requested = state?.getBoolean("requested") ?: false; requestOwner = state?.getString("owner")
        setContentView(TextView(this).apply { text = "NextCore 音频授权资源验证\n\n仅取得并释放系统投影授权。\n不读取屏幕、不录音、不保存画面。\n请手动操作系统同意窗口。"; textSize = 20f; setPadding(32, 64, 32, 32) })
        bound = bindService(Intent(this, ProjectionProbeService::class.java), connection, Context.BIND_AUTO_CREATE)
    }
    override fun onSaveInstanceState(state: Bundle) { state.putBoolean("requested", requested); state.putString("owner", requestOwner); super.onSaveInstanceState(state) }
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == 94) { service?.accept(resultCode, data); finish() }
    }
    override fun onDestroy() { if (bound) unbindService(connection); super.onDestroy() }
}
