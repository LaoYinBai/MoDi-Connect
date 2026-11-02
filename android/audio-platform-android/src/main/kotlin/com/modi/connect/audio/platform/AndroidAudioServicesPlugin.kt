package com.modi.connect.audio.platform

import com.modi.connect.core.plugins.*
import com.modi.connect.plugins.audio.*
import kotlinx.coroutines.*

/** Actual per-business source, created lazily after Channel admission. Platform owner supplies the exact
 * permission/FGS/projection binding; this plugin never asks an Activity for permission or owns a transport. */
class AndroidAudioServicesPlugin(private val createSource: suspend (IServiceBindingContext) -> CapturePcmSourceLease) : IPlugin, IServicePlugin {
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("builtin.audio.platform"), "modi.core", "0.1.0", "^0.1.20",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(AudioPlugin.pcmSource, "0.1.0")))
    }
    override suspend fun initialize(context: IPluginContext) { currentCoroutineContext().ensureActive() }
    override suspend fun release() { } // The host joins every owned service binding scope.
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publishAsyncFactory(AudioPlugin.pcmSource, IAudioPcmSource::class.java) { context ->
            if (context.business == null) throw ServiceAccessException(PluginFailureCode.Unauthorized)
            val holder = CompletableDeferred<CapturePcmSourceLease?>()
            context.resources.defer { holder.await()?.release() }
            var created: CapturePcmSourceLease? = null
            try {
                created = createSource(context); holder.complete(created)
                currentCoroutineContext().ensureActive(); created.service
            } catch (error: Throwable) { holder.complete(created); throw error }
        }
    }
}
