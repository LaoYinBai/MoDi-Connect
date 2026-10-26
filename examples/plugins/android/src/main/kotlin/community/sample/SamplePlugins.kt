package community.sample

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

class LocalPlugin : IPlugin, IBusinessPlugin {
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit
    override fun createInstance(context: IBusinessContext): IBusinessInstance {
        require(context.request.scope == BusinessScope.Local) { "Local scope required" }
        return LocalInstance(context)
    }
    private class LocalInstance(private val context: IBusinessContext) : IBusinessInstance {
        private var work: IOwnedWork? = null
        override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope,
            context.request.generation, BusinessInstanceState.Created)
            private set
        override suspend fun start() {
            check(work == null) { "Prior work must finish before Start" }
            work = context.resources.launch { awaitCancellation() }
            snapshot = snapshot.copy(state = BusinessInstanceState.Running)
        }
        override suspend fun stop() {
            work?.let {
                it.requestCancel()
                try { it.awaitCompletion() }
                catch (_: CancellationException) { currentCoroutineContext().ensureActive() }
                work = null
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
        }
    }
}

class ProviderPlugin : IPlugin, IServicePlugin {
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("sample.events"), Runnable::class.java) { Runnable { } }
    }
}

class PeerPlugin : IPlugin, IBusinessPlugin {
    override suspend fun initialize(context: IPluginContext) = Unit
    override suspend fun release() = Unit
    override fun createInstance(context: IBusinessContext): IBusinessInstance {
        require(context.request.scope is BusinessScope.PeerScope) { "Confirmed peer scope required" }
        return PeerInstance(context.request)
    }
    private class PeerInstance(request: BusinessInstanceRequest) : IBusinessInstance {
        override var snapshot = BusinessInstanceSnapshot(request.id, request.scope, request.generation, BusinessInstanceState.Created)
            private set
        override suspend fun start(): Unit = throw UnsupportedOperationException(
            "Peer messaging awaits an approved protocol adapter; no connection was attempted.")
        override suspend fun stop() { snapshot = snapshot.copy(state = BusinessInstanceState.Stopped) }
    }
}
