package com.modi.connect.pluginhosting

import android.app.*
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.*
import com.modi.connect.audio.platform.*
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.OwnedResourceScope
import kotlinx.coroutines.*
import org.json.JSONObject
import java.io.File

/** Test-only bound→foreground owner. Foreground starts after consent and lives until native release is observed. */
class ProjectionProbeService : Service() {
    private val resources = OwnedResourceScope()
    private val job = SupervisorJob()
    private val scope = CoroutineScope(job + Dispatchers.Main.immediate)
    private var alive = true
    private var started = false
    private var consent: ProjectionConsent? = null
    val request = ProjectionPermissionRequest(BusinessInstanceId.new(), ExecutionGeneration.from(1)) { alive }
    inner class LocalBinder : Binder() { val service get() = this@ProjectionProbeService }
    override fun onBind(intent: Intent?): IBinder { record("waiting-consent"); return LocalBinder() }
    fun accept(resultCode: Int, data: Intent?) {
        if (consent != null || started) return
        try {
            consent = request.accept(resultCode, data)
            startForegroundService(Intent(this, ProjectionProbeService::class.java))
        } catch (error: Exception) { record("failed", error); stopSelf() }
    }
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (started) return START_NOT_STICKY
        started = true
        val approved = consent ?: run { record("missing-consent"); stopSelf(); return START_NOT_STICKY }
        try {
            val channel = NotificationChannel("nextcore-audio-probe", "NextCore 音频资源验证", NotificationManager.IMPORTANCE_LOW).apply { setSound(null, null); enableVibration(false) }
            getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
            val notice = Notification.Builder(this, channel.id).setContentTitle("NextCore 音频资源探针").setContentText("仅验证授权资源取得与释放，不读取内容").setSmallIcon(android.R.drawable.ic_menu_info_details).build()
            startForeground(1913, notice, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } catch (error: Exception) { record("foreground-failed", error); stopSelf(); return START_NOT_STICKY }
        scope.launch {
            try {
                val native = approved.acquire(this@ProjectionProbeService, resources); record("acquired")
                delay(100)
                withTimeout(5000) { resources.stop() }
                check(native.state == ProjectionState.Closed) { "Native stop callback not observed" }
                record("closed")
            } catch (error: Exception) { record("failed", error) }
            finally { stopForeground(STOP_FOREGROUND_REMOVE); stopSelf() }
        }
        return START_NOT_STICKY
    }
    private fun record(stage: String, error: Exception? = null) {
        File(filesDir, "projection-probe-result.json").writeText(JSONObject().put("stage", stage).put("owner", request.owner.value.toString())
            .put("generation", request.generation.value).put("screenReaderCreated", false).put("audioRecorderCreated", false)
            .put("failureType", error?.javaClass?.simpleName ?: JSONObject.NULL).toString())
    }
    override fun onDestroy() {
        alive = false
        scope.launch { try { resources.stop() } catch (error: Exception) { record("cleanup-failed", error) } finally { job.complete() } }
        super.onDestroy()
    }
}
