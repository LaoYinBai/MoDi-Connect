package com.modi.connect.runtime

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.peers.*
import com.modi.connect.core.plugins.*
import com.modi.connect.peers.PeerDirectory
import java.time.Duration
import java.time.Instant
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class PeerDirectoryTest {
    private val lan = TransportProviderId.parse("transport.lan")
    @Test fun `invitation target expiry does not replace discovery or mark peer trusted`() {
        var now = Instant.now(); val directory = PeerDirectory { now }; val caller = PluginInstanceId.new()
        val source = directory.openSource(lan); source.observe("normal", 1, TransportEndpoint.parse("udp://127.0.0.1:1"), "candidate")
        val target = directory.confirmInvitationTarget(caller, PeerId.parse("invited"), com.modi.connect.core.protocols.ProtocolInvitationEndpoint(lan, TransportEndpoint.parse("opaque:invited")), now.plusSeconds(60))
        assertEquals(1, directory.getSnapshot().observations.size); assertTrue(directory.getSnapshot().peers.isEmpty()); assertEquals(TargetAvailability.Available, directory.getSnapshot().targets.single().availability)
        now = now.plusSeconds(120); assertEquals(TargetAvailability.Unavailable, directory.getSnapshot().targets.single().availability)
        assertThrows(ServiceAccessException::class.java) { directory.clearTarget(PluginInstanceId.new(), target) }; directory.clearTarget(caller, target); assertTrue(directory.getSnapshot().targets.isEmpty()); source.close()
    }
    @Test fun `different requesters keep independent confirmations and cannot revoke each other`() {
        val directory = PeerDirectory(); val source = directory.openSource(lan)
        source.observe("one", 1, TransportEndpoint.parse("opaque:a"), "One")
        source.observe("two", 1, TransportEndpoint.parse("opaque:b"), "Two")
        val seen = directory.getSnapshot().observations
        val ownerA = PluginInstanceId.new(); val ownerB = PluginInstanceId.new()
        val first = directory.confirmTarget(ownerA, seen[0].id); val second = directory.confirmTarget(ownerB, seen[1].id)
        assertEquals(2, directory.getSnapshot().targets.size)
        assertEquals(first, directory.createView(ownerA).getSnapshot().targets.single().confirmationId)
        assertEquals(second, directory.createView(ownerB).getSnapshot().targets.single().confirmationId)
        assertThrows(ServiceAccessException::class.java) { directory.clearTarget(ownerB, first) }
        directory.clearTarget(ownerA, first)
        assertEquals(second, directory.getSnapshot().targets.single().confirmationId); source.close()
    }
    @Test fun `same name and claim never merge candidates or grant trust`() {
        val directory = PeerDirectory(); val source = directory.openSource(lan)
        source.observe("one", 1, TransportEndpoint.parse("opaque:a"), "Phone", PeerId.parse("claimed"))
        source.observe("two", 1, TransportEndpoint.parse("opaque:b"), "Phone", PeerId.parse("claimed"))
        val snapshot = directory.getSnapshot()
        assertEquals(2, snapshot.observations.size); assertTrue(snapshot.peers.isEmpty()); assertTrue(snapshot.targets.isEmpty())
        source.close()
    }
    @Test fun `stale loss and old source do not erase replacement`() {
        val directory = PeerDirectory(); val first = directory.openSource(lan)
        first.observe("phone", 2, TransportEndpoint.parse("opaque:one"), "Phone"); first.lost("phone", 1)
        assertEquals(1, directory.getSnapshot().observations.size)
        val second = directory.openSource(lan)
        second.observe("phone", 1, TransportEndpoint.parse("opaque:new"), "Phone"); first.close()
        assertThrows(IllegalStateException::class.java) { first.lost("phone", 9) }
        assertEquals("opaque:new", directory.getSnapshot().observations.single().endpoint.value); second.close()
    }
    @Test fun `lost target never selects remaining candidate or changed endpoint`() {
        val directory = PeerDirectory(); val source = directory.openSource(lan)
        source.observe("a", 1, TransportEndpoint.parse("opaque:a"), "Same")
        source.observe("b", 1, TransportEndpoint.parse("opaque:b"), "Same")
        directory.confirmTarget(PluginInstanceId.new(), directory.getSnapshot().observations.single { it.endpoint.value == "opaque:a" }.id)
        source.observe("a", 2, TransportEndpoint.parse("opaque:changed"), "Same")
        assertEquals(TargetAvailability.Unavailable, directory.getSnapshot().targets.single().availability)
        assertEquals("opaque:a", directory.getSnapshot().targets.single().endpoint.value)
        source.lost("a", 3); assertEquals(TargetAvailability.Unavailable, directory.getSnapshot().targets.single().availability)
        assertEquals(1, directory.getSnapshot().observations.size); source.close()
    }
    @Test fun `changed identity claim invalidates confirmed target at same endpoint`() {
        val directory = PeerDirectory(); val source = directory.openSource(lan)
        source.observe("one", 1, TransportEndpoint.parse("opaque:a"), "Phone", PeerId.parse("first"))
        directory.confirmTarget(PluginInstanceId.new(), directory.getSnapshot().observations.single().id)
        source.observe("one", 2, TransportEndpoint.parse("opaque:a"), "Phone", PeerId.parse("other"))
        assertEquals(TargetAvailability.Unavailable, directory.getSnapshot().targets.single().availability)
        assertEquals(PeerId.parse("first"), directory.getSnapshot().targets.single().expectedPeer); source.close()
    }
    @Test fun `late observation cannot resurrect removed candidate`() {
        val directory = PeerDirectory(); val source = directory.openSource(lan)
        source.observe("phone", 1, TransportEndpoint.parse("opaque:a"), "Phone"); source.lost("phone", 3)
        source.observe("phone", 2, TransportEndpoint.parse("opaque:late"), "Phone")
        assertTrue(directory.getSnapshot().observations.isEmpty()); source.close()
    }
    @Test fun `expiration advances revision and retains offline known peer`() {
        var now = Instant.now(); val directory = PeerDirectory { now }; val source = directory.openSource(lan)
        directory.rememberPeer(PeerId.parse("offline"), "Retained")
        source.observe("phone", 1, TransportEndpoint.parse("opaque:a"), "Phone", ttl = Duration.ofSeconds(1))
        val revision = directory.getSnapshot().revision; now = now.plusSeconds(2)
        val after = directory.getSnapshot(); assertTrue(after.revision > revision)
        assertTrue(after.observations.isEmpty()); assertEquals(1, after.peers.size); source.close()
    }
    @Test fun `discovery cannot undo remembered peer revocation`() {
        val directory = PeerDirectory(); val peer = PeerId.parse("known"); val source = directory.openSource(lan)
        directory.rememberPeer(peer, "Mine"); directory.revokePeer(peer)
        source.observe("phone", 1, TransportEndpoint.parse("opaque:a"), "Mine", peer)
        assertEquals(PeerTrustState.Revoked, directory.getSnapshot().peers.single().trust)
        assertTrue(directory.getSnapshot().targets.isEmpty()); source.close()
    }
    @Test fun `actual SDK facade is immutable and consumer scoped`() = runBlocking {
        val directory = PeerDirectory(); val capability = CapabilityId.parse("peer.directory")
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val reader = OwnedResourceScope()
        val provider = PluginManifest(PluginId.parse("core.peers"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")))
        registry.bindPublisher(provider, PluginInstanceId.new(), owner).publish(capability, IPeerDirectory::class.java) { directory.createView(it.instanceId) }
        val consumer = PluginManifest(PluginId.parse("test.reader"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(capability, "^0.1.0")))
        val lease = registry.bindConsumer(consumer, PluginInstanceId.new(), reader).acquire(capability, IPeerDirectory::class.java)
        directory.rememberPeer(PeerId.parse("known"), "Mine"); val cached = lease.service
        assertFalse(cached is PeerDirectory); val snapshot = cached.getSnapshot(); assertEquals(1, snapshot.peers.size)
        assertThrows(UnsupportedOperationException::class.java) { (snapshot.peers as MutableList<KnownPeerSnapshot>).clear() }
        reader.stop(); assertThrows(ServiceAccessException::class.java) { cached.getSnapshot() }
        assertEquals(1, directory.getSnapshot().peers.size); owner.stop()
    }
}
