package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.peers.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

class PeerDirectoryPluginTest {
    @Test fun `peer core bootstraps without UI and closes discovery on shutdown`() = runBlocking<Unit> {
        val directory = PeerDirectory(); val plugin = PeerDirectoryPlugin(directory)
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(PeerDirectoryPlugin.declaration, { plugin })))
        host.initialize(); assertTrue(host.coreBootstrapSucceeded)
        val source = directory.openSource(TransportProviderId.parse("transport.lan"))
        source.observe("one", 1, TransportEndpoint.parse("opaque:a"), "Phone"); host.shutdown()
        assertThrows(IllegalStateException::class.java) { source.observe("late", 2, TransportEndpoint.parse("opaque:b"), "Late") }
        assertThrows(IllegalStateException::class.java) { directory.openSource(TransportProviderId.parse("transport.lan")) }
    }
    private fun consumer(cap: CapabilityId) = PluginManifest(PluginId.parse("test.consumer"), "test.publisher", "0.1.0", "*",
        roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(cap, "^0.1.0")))
    @Test fun `command lease only clears its own intents even within one plugin load`() = runBlocking<Unit> {
        val directory = PeerDirectory(); val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope()
        val a = OwnedResourceScope(); val b = OwnedResourceScope(); val caller = PluginInstanceId.new(); val cap = CapabilityId.parse("peer.targets")
        registry.bindPublisher(PeerDirectoryPlugin.declaration, PluginInstanceId.new(), owner).publish(cap, IPeerTargetCommands::class.java) {
            directory.createCommandsView(it.instanceId, (it as IServiceBindingContext).resources)
        }
        val one = registry.bindConsumer(consumer(cap), caller, a).acquire(cap, IPeerTargetCommands::class.java)
        val two = registry.bindConsumer(consumer(cap), caller, b).acquire(cap, IPeerTargetCommands::class.java)
        val source = directory.openSource(TransportProviderId.parse("transport.lan")); source.observe("one", 1, TransportEndpoint.parse("opaque:a"), "Phone")
        val observation = directory.getSnapshot().observations.single()
        one.service.confirmTarget(observation.id); val other = two.service.confirmTarget(observation.id)
        assertThrows(ServiceAccessException::class.java) { one.service.clearTarget(other) }
        one.release(); assertEquals(other, directory.getSnapshot().targets.single().confirmationId)
        two.release(); assertTrue(directory.getSnapshot().targets.isEmpty()); assertTrue(directory.getSnapshot().peers.isEmpty())
        source.close(); a.stop(); b.stop(); owner.stop()
    }
    @Test fun `slow observer does not block producer or fast observer and release joins callback`() = runBlocking<Unit> {
        val directory = PeerDirectory(); val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope()
        val a = OwnedResourceScope(); val b = OwnedResourceScope(); val cap = CapabilityId.parse("peer.updates")
        registry.bindPublisher(PeerDirectoryPlugin.declaration, PluginInstanceId.new(), owner).publish(cap, IPeerUpdates::class.java) {
            directory.createUpdatesView(it.instanceId, (it as IServiceBindingContext).resources)
        }
        val slow = registry.bindConsumer(consumer(cap), PluginInstanceId.new(), a).acquire(cap, IPeerUpdates::class.java)
        val fast = registry.bindConsumer(consumer(cap), PluginInstanceId.new(), b).acquire(cap, IPeerUpdates::class.java)
        val entered = CountDownLatch(1); val resume = CountDownLatch(1); val latest = CompletableDeferred<Unit>()
        slow.service.subscribe { entered.countDown(); check(resume.await(5, TimeUnit.SECONDS)) }
        assertTrue(entered.await(5, TimeUnit.SECONDS))
        fast.service.subscribe { snapshot -> if (snapshot.observations.any { it.advertisedName == "Latest" }) latest.complete(Unit) }
        val source = directory.openSource(TransportProviderId.parse("transport.lan"))
        repeat(12) { source.observe("one", (it + 1).toLong(), TransportEndpoint.parse("opaque:a"), if (it == 11) "Latest" else "Intermediate") }
        withTimeout(5000) { latest.await() }
        val release = async(start = CoroutineStart.UNDISPATCHED) { slow.release() }
        try { assertFalse(release.isCompleted) } finally { resume.countDown() }
        release.await(); assertEquals(PeerSubscriptionState.Active, fast.service.getStatus().state)
        fast.release(); source.close(); a.stop(); b.stop(); owner.stop()
    }
    @Test fun `observer failure stays queryable and belongs to its consumer`() = runBlocking<Unit> {
        val directory = PeerDirectory(); val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val cap = CapabilityId.parse("peer.updates")
        registry.bindPublisher(PeerDirectoryPlugin.declaration, PluginInstanceId.new(), owner).publish(cap, IPeerUpdates::class.java) {
            directory.createUpdatesView(it.instanceId, (it as IServiceBindingContext).resources)
        }
        val lease = registry.bindConsumer(consumer(cap), PluginInstanceId.new(), reader).acquire(cap, IPeerUpdates::class.java)
        lease.service.subscribe { error("synthetic observer failure") }
        withTimeout(5000) { while (lease.service.getStatus().state != PeerSubscriptionState.Failed) yield() }
        lease.release(); assertEquals(1, reader.workFailures.size); assertTrue(owner.workFailures.isEmpty())
        val source = directory.openSource(TransportProviderId.parse("transport.lan")); source.observe("alive", 1, TransportEndpoint.parse("opaque:a"), "Still works")
        assertEquals(1, directory.getSnapshot().observations.size); source.close(); reader.stop(); owner.stop()
    }
}
