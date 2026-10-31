package com.modi.connect.platform.notifications

import android.Manifest
import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.content.ContextCompat
import com.modi.connect.MainActivity
import com.modi.connect.sessions.RecoveryTarget
import java.security.MessageDigest

/** One immutable recovery episode, not a global last-error slot. OS owns posted notification.
 * Denied permission/channel fails closed; no Activity, permission prompt, connection or retry is created.
 */
class AndroidRecoveryNotificationSink(private val target: RecoveryTarget, private val submit: (String) -> Unit) {
    private val gate = Any()
    private var claimed = false
    private var submissionFailure: Exception? = null
    @Volatile var lastFailureCode: String? = null
        private set
    val deliveryConfirmed: Boolean get() = false

    fun notifyExhausted(actual: RecoveryTarget) = synchronized(gate) {
        require(actual == target) { "Notification belongs to another recovery scope" }
        if (claimed) { submissionFailure?.let { throw it }; return@synchronized }
        claimed = true
        val identity = "${target.session.value}:${target.business.value}:${target.generation.value}:${target.provider.value}"
        val tag = MessageDigest.getInstance("SHA-256").digest(identity.toByteArray(Charsets.UTF_8))
            .take(8).joinToString("") { "%02x".format(it) }
        try { submit(tag) }
        catch (error: Exception) { submissionFailure = error; lastFailureCode = "NOTIFICATION_SUBMISSION_FAILED"; throw error }
    }
    companion object {
        const val CHANNEL_ID = "modi.recovery"
        fun forContext(context: Context, target: RecoveryTarget): AndroidRecoveryNotificationSink {
            val app = context.applicationContext
            return AndroidRecoveryNotificationSink(target) { tag -> submitNative(app, tag) }
        }
        @SuppressLint("MissingPermission") // Explicit check, no prompt from a background recovery callback.
        private fun submitNative(context: Context, tag: String) {
            if (Build.VERSION.SDK_INT >= 33 && ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED)
                throw SecurityException("System notification permission denied")
            val manager = context.getSystemService(NotificationManager::class.java)
                ?: error("System notification service unavailable")
            if (!NotificationManagerCompat.from(context).areNotificationsEnabled())
                throw SecurityException("System notifications disabled")
            manager.createNotificationChannel(NotificationChannel(CHANNEL_ID, "连接恢复", NotificationManager.IMPORTANCE_DEFAULT).apply {
                setSound(null, null); enableVibration(false)
            })
            if (manager.getNotificationChannel(CHANNEL_ID)?.importance == NotificationManager.IMPORTANCE_NONE)
                throw SecurityException("Recovery notification channel disabled")
            val open = PendingIntent.getActivity(context, 7401, Intent(context, MainActivity::class.java),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
            val notice = NotificationCompat.Builder(context, CHANNEL_ID)
                .setSmallIcon(android.R.drawable.ic_dialog_info).setContentTitle("墨堤")
                .setContentText("连接重试 5 次仍未成功，请检查设备与链路后手动重试。")
                .setContentIntent(open).setAutoCancel(true).setSilent(true).build()
            manager.notify(tag, 7401, notice)
        }
    }
}
