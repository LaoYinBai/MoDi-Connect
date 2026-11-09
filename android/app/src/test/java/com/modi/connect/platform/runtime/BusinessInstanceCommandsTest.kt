package com.modi.connect.platform.runtime

import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.HostPluginDefinition
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files

class BusinessInstanceCommandsTest {
    @Test fun `actual product public controls create local instances and stale handles cannot restart or stop their replacement`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-business-command").toFile(); val product = NextCoreProductComposition.open(directory)
        val declaration = PluginManifest(PluginId.parse("test.public-business"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business)); var starts = 0; var stops = 0
        val plugin = object : IPlugin, IBusinessPlugin {
            override suspend fun initialize(context: IPluginContext) { }
            override suspend fun release() { }
            override fun createInstance(context: IBusinessContext): IBusinessInstance = object : IBusinessInstance {
                override val snapshot = context.request.let { BusinessInstanceSnapshot(it.id, it.scope, it.generation, BusinessInstanceState.Created) }
                override suspend fun start() { starts++ }
                override suspend fun stop() { stops++ }
            }
        }
        product.host.registerExternal(HostPluginDefinition(declaration, { plugin }))
        try {
            product.initialize(); product.host.activateExternal(declaration.id)
            val first = product.businessInstances.prepare(declaration.id, null); assertEquals(BusinessInstanceState.Running, product.businessInstances.start(first).state)
            assertEquals(BusinessInstanceState.Released, product.businessInstances.stop(first).state)
            val next = product.businessInstances.prepare(declaration.id, null); product.businessInstances.start(next)
            assertTrue(runCatching { product.businessInstances.start(first) }.exceptionOrNull() is ServiceAccessException)
            product.businessInstances.stop(first)
            assertTrue(product.businessInstances.getSnapshots().any { it.id == next.id && it.state == BusinessInstanceState.Running })
            product.businessInstances.stop(next); assertEquals(2, starts); assertEquals(2, stops)
        } finally { product.shutdown(); check(directory.deleteRecursively()) }
    }
}
