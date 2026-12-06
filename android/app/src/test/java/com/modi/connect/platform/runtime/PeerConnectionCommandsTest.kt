package com.modi.connect.platform.runtime
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.PluginFailureCode
import com.modi.connect.core.plugins.ServiceAccessException
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException
import com.modi.connect.ui.contracts.IClientUiBackend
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
            assertTrue(core.sessions.getSnapshot().sessions.isEmpty())

            // MP02-P17.1: Borrowed pairingAdmission exposes mode selection and clears denied SAS confirmations.
            assertEquals(ProtocolAuthorizationMode.LongTerm, core.pairingAdmission.getSnapshot().selectedMode)
            core.pairingAdmission.setSelectedMode(ProtocolAuthorizationMode.Temporary)
            assertEquals(ProtocolAuthorizationMode.Temporary, core.pairingAdmission.getSnapshot().selectedMode)
            assertTrue(runCatching {
                core.pairingAdmission.connectSasObservation(observed, ProtocolAuthorizationMode.Temporary)
            }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
            assertTrue(core.peerConnections.getPeers().targets.isEmpty())

            // OfficialUiHasNoPrivateBackendShortcut: IClientUiBackend exposes zero state/adapter internals.
            for (method in IClientUiBackend::class.java.declaredMethods) {
                assertFalse(method.returnType.name.contains("com.modi.connect.state"))
                assertFalse(method.returnType.name.contains("com.modi.connect.protocoladapter"))
            }
            assertTrue(IClientUiBackend::class.java.methods.any { it.name == "getPairingAdmission" })
            assertTrue(IClientUiBackend::class.java.methods.any { it.name == "getTrustDirectory" })
            assertTrue(IClientUiBackend::class.java.methods.any { it.name == "getTrustRecovery" })

            source.close()
        } finally { core.shutdown(); check(directory.deleteRecursively()) }
        assertEquals(PluginFailureCode.Unavailable, (runCatching { core.pairingAdmission.getSnapshot() }.exceptionOrNull() as? ServiceAccessException)?.code)
    }
}
