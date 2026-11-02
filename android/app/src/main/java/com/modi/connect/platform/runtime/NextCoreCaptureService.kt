package com.modi.connect.platform.runtime

import android.app.*
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.os.PowerManager
import com.modi.connect.MainActivity
import com.modi.connect.R
import kotlinx.coroutines.*
import java.util.UUID

/** Thin OS endpoint. Only live process-local request IDs can promote this service; no persisted restart,
 * global Runtime, capture loop, protocol, or unknown-device connection is started here. */
internal class NextCoreCaptureService : Service(), CaptureForegroundRegistry.Host {
    companion object {
        const val REQUEST = "com.modi.connect.nextcore.capture.request"
        private const val CHANNEL = "nextcore_audio"
        private const val NOTIFICATION = 1102
    }
    private val ended = CompletableDeferred<Unit>()
    override val destroyed: Deferred<Unit> get() = ended
    private var wakeLock: PowerManager.WakeLock? = null
    override fun onCreate() {
        super.onCreate()
        getSystemService(NotificationManager::class.java).createNotificationChannel(
            NotificationChannel(CHANNEL, getString(R.string.app_name), NotificationManager.IMPORTANCE_LOW))
    }
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val request = intent?.getStringExtra(REQUEST)?.let { runCatching { UUID.fromString(it) }.getOrNull() }
        try { CaptureForegroundRegistry.attach(request, this) }
        catch (_: Exception) {
            // The exact request's ready result already records failure. Preserve any other valid owner.
            try { CaptureForegroundRegistry.refresh(this) } catch (_: Exception) { finish() }
        }
        return START_NOT_STICKY // Process death does not restore consent, capture or active intent.
    }
    override fun onBind(intent: Intent?): IBinder? = null
    override fun applyTypes(mask: Int) {
        check(!ended.isCompleted)
        var types = 0
        if (mask and CaptureForegroundRegistry.MICROPHONE != 0) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
        if (mask and CaptureForegroundRegistry.PROJECTION != 0) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
        require(types != 0)
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val notification = Notification.Builder(this, CHANNEL).setSmallIcon(android.R.drawable.ic_media_play)
            .setContentTitle(getString(R.string.app_name)).setContentText("音频采集服务").setContentIntent(open).setOngoing(true).build()
        // SecurityException is returned through the request registry, never hidden as successful capture.
        startForeground(NOTIFICATION, notification, types)
        if (wakeLock == null) {
            wakeLock = (getSystemService(POWER_SERVICE) as PowerManager).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "MoDi::NextCoreCapture").apply {
                setReferenceCounted(false); acquire(2 * 60 * 60 * 1000L)
            }
        }
    }
    override suspend fun refresh() = withContext(Dispatchers.Main.immediate) { if (!ended.isCompleted) CaptureForegroundRegistry.refresh(this@NextCoreCaptureService) }
    override fun finish() { stopForeground(STOP_FOREGROUND_REMOVE); stopSelf() }
    override fun onDestroy() {
        wakeLock?.let { if (it.isHeld) it.release() }; wakeLock = null
        try { CaptureForegroundRegistry.destroyed(this) } finally { ended.complete(Unit); super.onDestroy() }
    }
}
