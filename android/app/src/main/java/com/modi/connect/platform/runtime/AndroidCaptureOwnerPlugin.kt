package com.modi.connect.platform.runtime

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import com.modi.connect.audio.platform.*
import com.modi.connect.core.plugins.*
import com.modi.connect.plugins.audio.CapturePcmSourceLease
import kotlinx.coroutines.*

/** Native permission/FGS owner for exact prepared business requests. No Activity or transport is owned here.
 * Configuration changes select the next intent; live link/route switches still require Stop then Start. */
internal class AndroidCaptureOwnerPlugin(private val context: Context?, private val client: () -> ProductBusinessPlugin,
    private val reconcileOnStart: suspend () -> MuteReconcileResult = {
        if (context == null) MuteReconcileResult.NONE else withContext(Dispatchers.IO) { AndroidMuteRecovery.reconcileOnColdStart(context) }
    }) : IPlugin {
    companion object {
        val declaration = PluginManifest(PluginId.parse("builtin.audio.capture-owner"), "modi.core", "0.1.0", "^0.1.20", roles = listOf(PluginRole.CoreService))
        private fun projection(route: Int) = route != 2
        private fun microphone(route: Int) = route == 2 || route == 3
    }
    private val gate = Any(); private val entries = mutableMapOf<BusinessInstanceId, Entry>()
    private var closing = false; private var route = 1; private var volume = 1f
    val selectedRoute get() = synchronized(gate) { route }
    val selectedVolume get() = synchronized(gate) { volume }
    @Volatile var muteRecoveryPending = false
        private set
    override suspend fun initialize(context: IPluginContext) {
        currentCoroutineContext().ensureActive(); context.resources.defer { release() }
        // Restore the previous process's volume lease before admitting another capture.
        muteRecoveryPending = try { reconcileOnStart() == MuteReconcileResult.FAILED }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { true }
    }
    fun selectRoute(value: Int) { require(value in 1..4); synchronized(gate) { check(!closing); route = value } }
    fun setVolume(value: Float): Float {
        require(value.isFinite()); val selected = value.coerceIn(0f, 1f)
        val inputs = synchronized(gate) { check(!closing); volume = selected; entries.values.flatMap { it.inputs } }
        inputs.forEach { it.volume = selected }; return selected
    }
    /** Called by the product's Prepare hook, before a permission dialog can be issued. */
    fun register(request: BusinessInstanceRequest, resources: IResourceScope) {
        val entry = synchronized(gate) {
            check(!closing && entries.size < 128 && request.id !in entries)
            Entry(request, route).also { entries[request.id] = it }
        }
        try { resources.defer { closeEntry(entry) } }
        catch (failure: Throwable) { synchronized(gate) { entries.remove(request.id) }; throw failure }
    }
    private fun requireEntry(request: BusinessInstanceRequest): Entry {
        val entry = synchronized(gate) { entries[request.id]?.takeIf { !closing && !it.closed && it.request == request } }
            ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
        if (!client().isCurrentPrepared(request)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        return entry
    }
    fun needsProjection(request: BusinessInstanceRequest): Boolean = projection(requireEntry(request).route)
    fun createProjectionRequest(request: BusinessInstanceRequest): ProjectionPermissionRequest {
        val entry = requireEntry(request)
        synchronized(gate) {
            check(projection(entry.route) && entry.permission == null && entry.foreground == null) { "Fresh projection request required" }
            return ProjectionPermissionRequest(request.id, request.generation) { client().isCurrentPrepared(request) }
                .also { entry.permission = it }
        }
    }
    fun acceptProjection(request: BusinessInstanceRequest, permission: ProjectionPermissionRequest, resultCode: Int, data: Intent?) {
        val entry = requireEntry(request)
        synchronized(gate) { check(entry.permission === permission && entry.consent == null && entry.foreground == null) { "Stale or replayed projection result" } }
        val consent = permission.accept(resultCode, data)
        synchronized(gate) { check(!entry.closed && entries[request.id] === entry); entry.consent = consent }
    }
    /** Runs only after user consent, before getMediaProjection or AudioRecord creation. */
    suspend fun prepare(request: BusinessInstanceRequest, resources: IResourceScope) {
        val entry = requireEntry(request); val app = context ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        if (muteRecoveryPending) throw ServiceAccessException(PluginFailureCode.CleanupIncomplete)
        if (app.checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) throw SecurityException("RECORD_AUDIO consent required")
        synchronized(gate) { if (projection(entry.route) && entry.consent == null) throw SecurityException("Fresh MediaProjection consent required") }
        val mask = (if (microphone(entry.route)) CaptureForegroundRegistry.MICROPHONE else 0) or
            (if (projection(entry.route)) CaptureForegroundRegistry.PROJECTION else 0)
        val lease = CaptureForegroundRegistry.register(request, mask, { client().isCurrentPrepared(request) }, {
            client().requestStopPrepared(request, PluginFailure(PluginFailureCode.Unavailable, "Foreground capture service ended"))
        })
        try { resources.defer { lease.close() } }
        catch (failure: Throwable) { withContext(NonCancellable) { lease.close() }; throw failure }
        synchronized(gate) { check(entry.foreground == null && !entry.closed); entry.foreground = lease }
        withContext(Dispatchers.Main.immediate) {
            client().runWhilePrepared(request) {
                lease.launch { id ->
                    checkNotNull(app.startForegroundService(Intent(app, NextCoreCaptureService::class.java).putExtra(NextCoreCaptureService.REQUEST, id.toString()))) {
                        "Capture foreground service unavailable"
                    }
                }
            }
        }
        lease.awaitReady(); currentCoroutineContext().ensureActive(); requireEntry(request)
    }
    suspend fun createSource(binding: IServiceBindingContext): CapturePcmSourceLease {
        val request = binding.business ?: throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val entry = requireEntry(request); val app = context ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val foreground = synchronized(gate) { entry.foreground } ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val host = foreground.awaitReady() as? NextCoreCaptureService ?: throw ServiceAccessException(PluginFailureCode.Incompatible)
        check(!host.destroyed.isCompleted) { "Foreground service ended" }
        val inputs = mutableListOf<AndroidAudioCaptureInput>()
        if (microphone(entry.route)) inputs += AndroidAudioCaptureInput.microphone()
        if (projection(entry.route)) {
            val consent = synchronized(gate) { entry.consent } ?: throw SecurityException("MediaProjection consent unavailable")
            val owner = consent.acquire(host, binding.resources)
            binding.resources.launch {
                owner.awaitStopped()
                client().requestStopPrepared(request, PluginFailure(PluginFailureCode.Unavailable, "MediaProjection permission ended"))
            }
            inputs += AndroidAudioCaptureInput.system(owner, request, app)
        }
        synchronized(gate) { check(!entry.closed); inputs.forEach { it.volume = volume }; entry.inputs.addAll(inputs) }
        binding.resources.defer { synchronized(gate) { entry.inputs.removeAll(inputs.toSet()) } }
        return CapturePcmSourceLease(inputs, configuredRoute = entry.route)
    }
    private suspend fun closeEntry(entry: Entry) {
        synchronized(gate) { entry.closed = true; entry.permission = null; entry.consent = null }
        entry.foreground?.close()
        synchronized(gate) { if (entries[entry.request.id] === entry) entries.remove(entry.request.id) }
    }
    override suspend fun release() {
        val snapshot = synchronized(gate) { closing = true; entries.values.toList() }
        val failures = mutableListOf<Throwable>()
        snapshot.forEach { try { closeEntry(it) } catch (failure: Throwable) { failures.add(failure) } }
        if (failures.isNotEmpty()) throw IllegalStateException("Capture intent cleanup incomplete").also { failure -> failures.forEach(failure::addSuppressed) }
    }
    private class Entry(val request: BusinessInstanceRequest, val route: Int) {
        var permission: ProjectionPermissionRequest? = null; var consent: ProjectionConsent? = null
        var foreground: CaptureForegroundRegistry.Lease? = null; var closed = false
        val inputs = mutableListOf<AndroidAudioCaptureInput>()
    }
}
