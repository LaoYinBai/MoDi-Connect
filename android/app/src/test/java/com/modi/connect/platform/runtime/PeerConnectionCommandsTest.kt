package com.modi.connect.platform.runtime
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files
class PeerConnectionCommandsTest {
    @Test fun `actual generic public connection control clears repeated denied confirmations and never fabricates sessions`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-peer-commands").toFile(); val core = NextCoreProductComposition.open(directory)
        try {
            core.initialize(); val source = core.peers.openSource(TransportProviderId.parse("community.fifth"))
            source.observe("target", 1, TransportEndpoint.parse("custom:opaque"), "Untrusted nearby phone", null)
            val observed = core.peerConnections.getPeers().observations.single().id
            repeat(150) { assertTrue(runCatching { core.peerConnections.connectObservation(observed) }.exceptionOrNull() is ProtocolCapabilityUnavailableException) }
            assertTrue(core.peerConnections.getPeers().targets.isEmpty()); assertTrue(core.peerConnections.getSessions().isEmpty())
            assertTrue(runCatching { core.peerConnections.createInvitation(listOf(TransportProviderId.parse("community.fifth"))) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
            assertTrue(core.sessions.getSnapshot().sessions.isEmpty()); source.close()
        } finally { core.shutdown(); check(directory.deleteRecursively()) }
    }
}
