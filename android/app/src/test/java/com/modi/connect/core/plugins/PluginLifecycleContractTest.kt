package com.modi.connect.core.plugins

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class PluginLifecycleContractTest {
    @Test fun `one plugin creates independent local instances`() = runBlocking {
        val plugin = LocalPlugin()
        plugin.initialize(TestContext())
        val first = plugin.createInstance(TestBusinessContext(BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.Local, ExecutionGeneration.from(1))))
        val second = plugin.createInstance(TestBusinessContext(BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.Local, ExecutionGeneration.from(1))))
        first.start()
        second.start()
        first.stop()
        assertEquals(BusinessInstanceState.Stopped, first.snapshot.state)
        assertEquals(BusinessInstanceState.Running, second.snapshot.state)
        assertNotEquals(first.snapshot.id, second.snapshot.id)
        second.stop()
        plugin.release()
    }

    @Test fun `generation is positive and cannot wrap`() {
        assertThrows(IllegalArgumentException::class.java) { ExecutionGeneration.from(0) }
        assertEquals(2L, ExecutionGeneration.from(1).next().value)
        assertThrows(ArithmeticException::class.java) { ExecutionGeneration.from(Long.MAX_VALUE).next() }
        assertNotEquals(BusinessInstanceId.new(), BusinessInstanceId.new())
        assertNotEquals(ConnectionId.new(), ConnectionId.new())
    }

    @Test fun `stop failure snapshot does not imply completed cleanup`() {
        val snapshot = BusinessInstanceSnapshot(BusinessInstanceId.new(), BusinessScope.Local,
            ExecutionGeneration.from(1), BusinessInstanceState.StopFailed,
            PluginFailure(PluginFailureCode.CleanupIncomplete, "own cleanup has not converged"))
        assertNotEquals(BusinessInstanceState.Stopped, snapshot.state)
        assertEquals(PluginFailureCode.CleanupIncomplete, snapshot.failure!!.code)
    }

    private class LocalPlugin : IPlugin, IBusinessPlugin {
        override suspend fun initialize(context: IPluginContext) = Unit
        override suspend fun release() = Unit
        override fun createInstance(context: IBusinessContext): IBusinessInstance = LocalInstance(context.request)
    }

    private class LocalInstance(request: BusinessInstanceRequest) : IBusinessInstance {
        override var snapshot = BusinessInstanceSnapshot(request.id, request.scope,
            request.generation, BusinessInstanceState.Created)
            private set
        override suspend fun start() { snapshot = snapshot.copy(state = BusinessInstanceState.Running) }
        override suspend fun stop() { snapshot = snapshot.copy(state = BusinessInstanceState.Stopped) }
    }

    private class TestContext : IPluginContext, IServiceResolver {
        override val pluginId = PluginId.parse("community.local")
        override val instanceId = PluginInstanceId.new()
        override val services: IServiceResolver = this
        override val resources: IResourceScope get() = throw UnsupportedOperationException("No load work in this contract fixture")
        override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> =
            throw UnsupportedOperationException("This local consumer requires no services.")
    }
    private class TestBusinessContext(override val request: BusinessInstanceRequest) : IBusinessContext {
        override val resources: IResourceScope get() = throw UnsupportedOperationException("No background work in this contract fixture")
        override val services: IServiceResolver get() = throw UnsupportedOperationException("No business services requested")
    }
}
