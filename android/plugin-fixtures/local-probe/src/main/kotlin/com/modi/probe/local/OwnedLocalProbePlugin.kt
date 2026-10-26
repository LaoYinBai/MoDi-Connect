package com.modi.probe.local

import com.modi.connect.core.plugins.*
import com.modi.probe.private.ProbeMessage
import kotlinx.coroutines.awaitCancellation
import java.util.concurrent.atomic.AtomicInteger

/** Separate DEX fixture: deliberately leaves registered work cleanup to the actual Runtime owner. */
class OwnedLocalProbePlugin : IPlugin, IBusinessPlugin {
    private val cleanups = AtomicInteger()
    val cleanupCount: Int get() = cleanups.get()
    val dependencyIdentity: String get() = ProbeMessage.identity
    override suspend fun initialize(context: IPluginContext) {
        context.services.acquire(CapabilityId.parse("test.events"), Runnable::class.java).service.run()
    }
    override suspend fun release() { }
    override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
        override val snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope,
            context.request.generation, BusinessInstanceState.Created)
        override suspend fun start() {
            context.resources.launch { awaitCancellation() }
            context.resources.defer { cleanups.incrementAndGet(); Unit }
        }
        override suspend fun stop() { /* Runtime must join and clean only this instance's registered scope. */ }
    }
}
