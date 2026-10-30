package com.modi.connect.audio.platform

import com.modi.connect.core.plugins.*
import com.modi.connect.plugins.audio.*
import kotlinx.coroutines.*

/** Official audio platform composition for one business scope. No Session/channel authorization
 * is inferred here. The host supplies the approved channel resolver and current capture factory.
 * Register cleanup before creating a lazy usage, so late acquisition cannot escape scope closure.
 */
class AndroidAudioServiceResolver(
    private val approved: IServiceResolver,
    private val resources: IResourceScope,
    private val createSource: () -> CapturePcmSourceLease,
) : IServiceResolver {
    override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> {
        currentCoroutineContext().ensureActive()
        if (capability != AudioPlugin.pcmSource) return approved.acquire(capability, contract)
        require(contract == IAudioPcmSource::class.java) { "Audio capture contract mismatch" }
        val holder = CompletableDeferred<CapturePcmSourceLease?>()
        resources.defer { holder.await()?.release() }
        var usage: CapturePcmSourceLease? = null
        try {
            usage = createSource(); holder.complete(usage)
            currentCoroutineContext().ensureActive()
            val result = usage
            return object : IServiceLease<T> {
                override val service: T = contract.cast(result.service)
                override suspend fun release() = result.release()
            }
        } catch (error: Exception) {
            holder.complete(usage)
            withContext(NonCancellable) { try { usage?.release() } catch (cleanup: Exception) { error.addSuppressed(cleanup) } }
            throw error
        }
    }
}
