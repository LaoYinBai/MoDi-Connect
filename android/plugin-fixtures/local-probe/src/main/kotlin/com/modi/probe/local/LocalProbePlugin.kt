package com.modi.probe.local

import com.modi.connect.core.plugins.*
import com.modi.probe.private.ProbeMessage
import kotlinx.coroutines.*

/** Self-authored external probe. Never a dependency of shipping app code. */
class LocalProbePlugin : IPlugin, IBusinessPlugin {
    val dependencyIdentity: String get() = ProbeMessage.identity
    var failRelease = false
    private var initialized = false
    private val instances = mutableListOf<ProbeInstance>()
    override suspend fun initialize(context: IPluginContext) { initialized = true }
    override fun createInstance(context: IBusinessContext): IBusinessInstance {
        check(initialized) { "Not initialized" }
        return ProbeInstance(context.request).also(instances::add)
    }
    override suspend fun release() {
        check(!failRelease) { "Injected fixture cleanup failure" }
        instances.forEach { it.stop() }
        instances.clear()
        initialized = false
    }
    private class ProbeInstance(request: BusinessInstanceRequest) : IBusinessInstance {
        override var snapshot = BusinessInstanceSnapshot(request.id, request.scope, request.generation, BusinessInstanceState.Created)
            private set
        private var ownedScope: CoroutineScope? = null
        override suspend fun start() {
            check(ownedScope == null) { "Already running" }
            ownedScope = CoroutineScope(SupervisorJob() + Dispatchers.Default).also { scope ->
                scope.launch { awaitCancellation() }
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Running)
        }
        override suspend fun stop() {
            ownedScope?.coroutineContext?.job?.cancelAndJoin()
            ownedScope = null
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
        }
    }
}
