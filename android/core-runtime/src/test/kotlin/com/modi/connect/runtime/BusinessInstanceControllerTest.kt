package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.io.IOException
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class BusinessInstanceControllerTest {
    @Test fun `independent instances own separate scopes`() = runBlocking {
        val plugin = TestPlugin()
        val first = controller(plugin)
        val second = controller(plugin)
        first.start(); second.start()
        assertNotSame(plugin.created[0].context.resources, plugin.created[1].context.resources)
        first.stop()
        assertEquals(BusinessInstanceState.Stopped, first.snapshot.state)
        assertEquals(BusinessInstanceState.Running, second.snapshot.state)
        second.stop()
    }

    @Test fun `stop failure forbids replacement`() = runBlocking {
        val plugin = TestPlugin(failStop = true)
        val owner = controller(plugin)
        owner.start()
        assertTrue(runCatching { owner.stop() }.exceptionOrNull() is OwnedCleanupException)
        assertEquals(BusinessInstanceState.StopFailed, owner.snapshot.state)
        assertTrue(runCatching { owner.start() }.exceptionOrNull() is IllegalStateException)
        assertEquals(1, plugin.created.size)
    }

    @Test fun `stop waits for in flight startup and ignores late plugin state`() = runBlocking {
        val plugin = TestPlugin(startGate = CompletableDeferred())
        val owner = controller(plugin)
        val starting = async { runCatching { owner.start() } }
        withTimeout(3000) { plugin.entered.await() }
        val stopping = async { owner.stop() }
        while (owner.snapshot.state != BusinessInstanceState.Stopping) yield()
        assertFalse(stopping.isCompleted)
        plugin.startGate!!.complete(Unit)
        assertTrue(starting.await().exceptionOrNull() is CancellationException)
        stopping.await()
        plugin.created.single().lateRunning()
        assertEquals(BusinessInstanceState.Stopped, owner.snapshot.state)
    }

    @Test fun `restart advances generation and duplicate stop is single flight`() = runBlocking {
        val plugin = TestPlugin()
        val owner = controller(plugin)
        owner.start()
        val generation = owner.snapshot.generation
        coroutineScope { listOf(async { owner.stop() }, async { owner.stop() }).awaitAll() }
        assertEquals(1, plugin.created.single().stopCalls)
        owner.start()
        assertEquals(generation.next(), owner.snapshot.generation)
        owner.stop()
    }

    @Test fun `runtime cleans registered work when plugin forgets`() = runBlocking {
        val plugin = TestPlugin(registerWork = true)
        val owner = controller(plugin)
        owner.start()
        owner.stop()
        assertEquals(1, plugin.created.single().cleanupCount)
        assertTrue(runCatching { plugin.created.single().ownedWork!!.awaitCompletion() }.exceptionOrNull() is CancellationException)
    }

    @Test fun `background fault is observable and clean owner can explicitly restart`() = runBlocking {
        val plugin = TestPlugin(registerWork = true, failWork = true, workGate = CompletableDeferred())
        val owner = controller(plugin)
        owner.start()
        plugin.workGate!!.complete(Unit)
        withTimeout(3000) { while (owner.snapshot.state == BusinessInstanceState.Running) delay(1) }
        owner.stop()
        assertEquals(BusinessInstanceState.Stopped, owner.snapshot.state)
        assertNotNull(owner.snapshot.failure)
        plugin.failWork = false
        owner.start()
        assertEquals(BusinessInstanceState.Running, owner.snapshot.state)
        owner.stop()
    }

    private fun controller(plugin: TestPlugin) = BusinessInstanceController(plugin, BusinessInstanceId.new(), BusinessScope.Local) { _, _ -> EmptyServices() }
    private class EmptyServices : IServiceResolver {
        override suspend fun <T : Any> acquire(capability: CapabilityId, contract: Class<T>): IServiceLease<T> =
            throw UnsupportedOperationException("This local fixture requires no services")
    }
    private class TestPlugin(val failStop: Boolean = false, val registerWork: Boolean = false,
        var failWork: Boolean = false, val startGate: CompletableDeferred<Unit>? = null,
        val workGate: CompletableDeferred<Unit>? = null) : IBusinessPlugin {
        val entered = CompletableDeferred<Unit>()
        val created = mutableListOf<TestInstance>()
        override fun createInstance(context: IBusinessContext): IBusinessInstance =
            TestInstance(this, context).also(created::add)
    }
    private class TestInstance(val plugin: TestPlugin, val context: IBusinessContext) : IBusinessInstance {
        override var snapshot = BusinessInstanceSnapshot(context.request.id, context.request.scope,
            context.request.generation, BusinessInstanceState.Created)
            private set
        var stopCalls = 0
        var cleanupCount = 0
        var ownedWork: IOwnedWork? = null
        override suspend fun start() {
            plugin.entered.complete(Unit)
            if (plugin.startGate != null) withContext(NonCancellable) { plugin.startGate.await() }
            if (plugin.registerWork) {
                ownedWork = context.resources.launch {
                    plugin.workGate?.await()
                    if (plugin.failWork) throw IOException("injected work failure")
                    awaitCancellation()
                }
                context.resources.defer { cleanupCount++ }
            }
            snapshot = snapshot.copy(state = BusinessInstanceState.Running)
        }
        override suspend fun stop() {
            stopCalls++
            if (plugin.failStop) throw IOException("injected Stop failure")
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopped)
        }
        fun lateRunning() { snapshot = snapshot.copy(state = BusinessInstanceState.Running) }
    }
}
