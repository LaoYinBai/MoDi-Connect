package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class BusinessRetirementTest {
    @Test fun `native owner retires businesses without stale restart or budget exhaustion`() = runBlocking { withTimeout(5000) {
        val manifest = PluginManifest(PluginId.parse("test.retirement"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(manifest, { Plugin() }))); host.initialize()
        repeat(150) {
            val business = host.createBusiness(manifest.id, BusinessScope.Local); business.start(); business.release()
            assertEquals(BusinessInstanceState.Released, business.snapshot.state); assertTrue(runCatching { business.start() }.isFailure)
        }
        host.shutdown()
    } }
    private class Plugin : IPlugin, IBusinessPlugin {
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
            override val snapshot = context.request.let { BusinessInstanceSnapshot(it.id, it.scope, it.generation, BusinessInstanceState.Created) }
            override suspend fun start() { }
            override suspend fun stop() { }
        }
    }
}
