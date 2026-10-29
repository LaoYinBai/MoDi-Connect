package com.modi.connect.sessions

import com.modi.connect.core.plugins.*
import com.modi.connect.core.sessions.*
import kotlinx.coroutines.*

/** Core composition exports caller-scoped activity, never physical transport or session mutation authority. */
class SessionDirectoryPlugin(private val sessions: SessionRegistry, private val connections: ConnectionLeasePool) : IPlugin, IServicePlugin {
    private val gate = Any()
    private var stop: Deferred<Unit>? = null
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.sessions"), "modi.core", "0.1.0", "^0.1.4",
            roles = listOf(PluginRole.CoreService), providedServices = listOf("session.directory", "session.updates").map { ProvidedService(CapabilityId.parse(it), "0.1.0") })
    }
    override suspend fun initialize(context: IPluginContext) { context.resources.defer { stop() } }
    override fun registerServices(publisher: IServicePublisher) {
        publisher.publish(CapabilityId.parse("session.directory"), ISessionDirectory::class.java) { sessions.createView(it.instanceId) }
        publisher.publish(CapabilityId.parse("session.updates"), ISessionUpdates::class.java) {
            sessions.createUpdatesView(it.instanceId, (it as? IServiceBindingContext ?: throw ServiceAccessException(PluginFailureCode.Incompatible)).resources)
        }
    }
    override suspend fun release() { stop() }
    private suspend fun stop() {
        val operation = synchronized(gate) {
            stop ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try { sessions.requestStop(); connections.close(); sessions.completeStop() } finally { root.complete() }
                }.also { stop = it }
            }
        }
        operation.start(); operation.await()
    }
}
