package com.modi.connect.runtime

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.sessions.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test

class BusinessChannelFactoryTest {
    @Test fun `ordinary SDK business gets exact Session and stopping factory does not close other usage`() = runBlocking { withTimeout(5000) {
        val peer = PeerId.parse("remote"); val registry = SessionRegistry(PeerId.parse("local")); val pool = ConnectionLeasePool(registry)
        val protocol = ProtocolSessionOwnerTest.Protocol(); val sessions = SessionDirectoryPlugin(registry, pool, protocol, { PluginInstanceId.new() })
        lateinit var host: PluginRuntimeHost
        val channels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, { _, purpose, _ -> purpose.value == "test.data" })
        val consumer = Consumer(); val manifest = PluginManifest(PluginId.parse("community.factory-consumer"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business),
            providedCapabilities = listOf(CapabilityId.parse("test.data")), serviceDependencies = listOf(ServiceDependency(BusinessChannelServicesPlugin.factoryCapability, "^0.1.0")))
        host = PluginRuntimeHost(listOf(HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessions }),
            HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { channels }), HostPluginDefinition(manifest, { consumer })))
        host.initialize(); val wire = ProtocolSessionOwnerTest.Wire(); val session = sessions.openRegisteredConnection(pool.register(peer, wire), peer)
        val owner = host.snapshots.single { it.id == manifest.id }.instanceId
        val unbound = host.createBusiness(manifest.id, BusinessScope.forPeer(peer)); assertTrue(runCatching { unbound.start() }.isFailure); unbound.stop()
        val a = host.createBusiness(manifest.id, BusinessScope.forPeer(peer)); val b = host.createBusiness(manifest.id, BusinessScope.forPeer(peer))
        val bindA = channels.bind(owner, request(a), session); val bindB = channels.bind(owner, request(b), session)
        a.start(); b.start()
        val laneA = checkNotNull(consumer.instances[a.snapshot.id]?.lane); val laneB = checkNotNull(consumer.instances[b.snapshot.id]?.lane)
        assertEquals(session.getSnapshot().binding.sessionId, laneA.sessionId); assertEquals(a.snapshot.id, laneA.ownerId)
        assertNotNull(laneA.receiveMessages().first().sequence)
        laneA.updateLocalProperties(ChannelProperties(listOf(ChannelProperty("test.local", "value"))))
        assertEquals("value", protocol.lease!!.channels.single { it.ownerId == a.snapshot.id }.localProperties!!.values.single().value)
        assertEquals("test.peer", laneA.watchPeerProperties().first().values.single().name)
        bindA.close(); assertTrue(runCatching { laneA.updateLocalProperties(ChannelProperties(emptyList())) }.isFailure); assertTrue(runCatching { laneA.send(byteArrayOf(1)) }.isFailure); laneB.send(byteArrayOf(1))
        a.stop(); assertEquals(0, wire.closes); laneB.send(byteArrayOf(1)); assertTrue(runCatching { laneA.send(byteArrayOf(1)) }.isFailure)
        b.stop(); assertEquals(0, wire.closes); bindA.close(); bindB.close(); host.shutdown(); assertEquals(1, wire.closes)
    } }
    private fun request(controller: BusinessInstanceController) = controller.snapshot.let { BusinessInstanceRequest(it.id, it.scope, it.generation) }
    private class Consumer : IPlugin, IBusinessPlugin {
        val instances = mutableMapOf<BusinessInstanceId, Instance>()
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override fun createInstance(context: IBusinessContext): IBusinessInstance = Instance(context).also { instances[context.request.id] = it }
    }
    private class Instance(private val context: IBusinessContext) : IBusinessInstance {
        private var factory: IServiceLease<IChannelFactory>? = null
        var lane: IChannelMessageLease? = null
        override var snapshot = context.request.let { BusinessInstanceSnapshot(it.id, it.scope, it.generation, BusinessInstanceState.Created) }
        override suspend fun start() {
            val service = context.services.acquire(BusinessChannelServicesPlugin.factoryCapability, IChannelFactory::class.java); factory = service
            lane = service.service.openMessages(ChannelId.parse("test/primary"), CapabilityId.parse("test.data"), ChannelFlowDirection.Duplex)
            snapshot = snapshot.copy(state = BusinessInstanceState.Running)
        }
        override suspend fun stop() { lane?.release(); factory?.release() }
    }
}
