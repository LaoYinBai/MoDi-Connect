package com.modi.connect.audio.platform

import android.app.Activity
import android.app.Service
import android.content.Intent
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Handler
import android.os.Looper
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.CancellationException
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/** Host creates one request per authorized generation; UI only returns its result, not a reusable global token. */
class ProjectionPermissionRequest(val owner: BusinessInstanceId, val generation: ExecutionGeneration, private val stillCurrent: () -> Boolean) {
    init { require(owner.value != UUID(0, 0) && generation.value > 0) }
    private val handled = AtomicBoolean(false)
    fun accept(resultCode: Int, data: Intent?): ProjectionConsent {
        check(handled.compareAndSet(false, true)) { "Projection result already handled" }
        ensureCurrent()
        if (resultCode != Activity.RESULT_OK || data == null) throw SecurityException("MediaProjection consent declined")
        return ProjectionConsent(this, Intent(data))
    }
    internal fun ensureCurrent() { if (!stillCurrent()) throw CancellationException("Capture owner/generation is no longer current") }
}

class ProjectionConsent internal constructor(private val request: ProjectionPermissionRequest, private val data: Intent) {
    private val consumed = AtomicBoolean(false)
    /** Foreground service must already be active. System permissions remain system-managed, no shell bypass. */
    suspend fun acquire(service: Service, resources: IResourceScope): ProjectionOwner = ProjectionOwner.acquireHandle(resources, request.owner, request.generation) {
        check(consumed.compareAndSet(false, true)) { "Projection consent already consumed; request fresh consent" }
        request.ensureCurrent()
        val manager = service.getSystemService(MediaProjectionManager::class.java)
        val projection = manager.getMediaProjection(Activity.RESULT_OK, data) ?: throw SecurityException("MediaProjection unavailable")
        AndroidProjectionHandle(projection)
    }
}

private class AndroidProjectionHandle(override val projection: MediaProjection) : IAndroidProjectionHandle {
    private var callback: MediaProjection.Callback? = null
    override fun register(onStopped: () -> Unit) {
        val next = object : MediaProjection.Callback() { override fun onStop() = onStopped() }
        projection.registerCallback(next, Handler(Looper.getMainLooper())); callback = next
    }
    override fun unregister() { callback?.let(projection::unregisterCallback); callback = null }
    override fun stop() = projection.stop()
}
