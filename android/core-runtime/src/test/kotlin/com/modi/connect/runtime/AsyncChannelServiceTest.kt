package com.modi.connect.runtime

import com.modi.connect.core.channels.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.sessions.ConnectionLeasePool
import com.modi.connect.sessions.SessionRegistry
import com.modi.connect.sessions.ProtocolSessionOwner
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.first
import org.junit.Assert.*
import org.junit.Test

class AsyncChannelServiceTest {
    @Test fun `public sdk acquires real bound message channel through async scoped factory`() = runBlocking { withTimeout(5000) {
        val peer = PeerId.parse("remote"); val sessions = SessionRegistry(PeerId.parse("local")); val root = OwnedResourceScope()
        val wire = ProtocolSessionOwnerTest.Wire(); val protocol = ProtocolSessionOwnerTest.Protocol()
        val session = ProtocolSessionOwner.open(sessions, ConnectionLeasePool(sessions).register(peer, wire), peer,
            PluginInstanceId.new(), PluginInstanceId.new(), protocol, root, { })
        val cap = CapabilityId.parse("test.channel.message"); val registry = ScopedServiceRegistry(); val provider = OwnedResourceScope()
        val declaration = PluginManifest(PluginId.parse("core.test-channels"), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService),
            providedServices = listOf(ProvidedService(cap, "0.1.0")))
        registry.bindPublisher(declaration, PluginInstanceId.new(), provider).publishAsyncFactory(cap, IChannelMessageLease::class.java) { context ->
            val request = requireNotNull(context.business)
            val channel = session.openChannel(context.instanceId, request, ChannelId.parse("test/primary"), cap, ChannelFlowDirection.Duplex, context.resources)
            channel as? IChannelMessageLease ?: error("Actual message capability required")
        }
        val consumer = PluginManifest(PluginId.parse("community.sdk-consumer"), "test", "0.1.0", "*", roles = listOf(PluginRole.Business),
            serviceDependencies = listOf(ServiceDependency(cap, "^0.1.0")))
        val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val requestA = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(peer), ExecutionGeneration.from(1))
        val requestB = requestA.copy(id = BusinessInstanceId.new())
        val one = registry.bindConsumer(consumer, PluginInstanceId.new(), a, requestA).acquire(cap, IChannelMessageLease::class.java)
        val two = registry.bindConsumer(consumer, PluginInstanceId.new(), b, requestB).acquire(cap, IChannelMessageLease::class.java)
        assertEquals(requestA.id, one.service.ownerId); assertFalse(one.service is IHostControl)
        assertEquals(ChannelSequence.from(22uL, 16), one.service.receiveMessages().first().sequence)
        val cached = one.service; one.release(); assertTrue(runCatching { cached.ownerId }.exceptionOrNull() is ServiceAccessException)
        assertEquals(1, sessions.getSnapshot().sessions.single().businesses.size); two.service.send(byteArrayOf(1)); assertEquals(0, wire.closes)
        provider.stop(); assertTrue(sessions.getSnapshot().sessions.single().businesses.isEmpty())
        assertTrue(runCatching { two.service.send(byteArrayOf(1)) }.exceptionOrNull() is ServiceAccessException)
        a.stop(); b.stop(); assertEquals(0, a.pendingCleanupCount); assertEquals(0, b.pendingCleanupCount)
        root.stop(); assertEquals(1, wire.closes)
    } }
}
