package com.modi.connect.core.plugins

import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.transports.*
import com.modi.connect.core.channels.IChannelLease
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class TransportRoleContractTest {
    @Test fun `wan discovery needs no connect role or fixed transport enum`() = runBlocking {
        val discovery = WanDiscovery()
        val candidates = discovery.discover()
        assertEquals("community.wan", discovery.descriptor.id.value)
        assertEquals(1, candidates.size)
        assertFalse(ITransportConnector::class.java.isInstance(discovery))
        assertEquals("opaque-endpoint", candidates.single().endpoint.value)
    }

    @Test fun `business usage exposes no physical connection authority`() {
        val names = IChannelLease::class.java.methods.map { it.name }
        assertFalse(names.contains("close"))
        assertFalse(names.contains("connect"))
        assertFalse(names.contains("register"))
        assertTrue(names.contains("release"))
    }

    @Test fun `local send receipt is bounded not remote acknowledgement`() {
        assertEquals(13, TransportSendReceipt(13).bytesTransferred)
        assertThrows(IllegalArgumentException::class.java) { TransportSendReceipt(-1) }
    }

    private class WanDiscovery : ITransport, ITransportDiscovery {
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("community.wan"),
            TransportDeliveryMode.Message, 4096)
        override suspend fun discover() = listOf(TransportObservation(TransportEndpoint.parse("opaque-endpoint"), "Candidate"))
    }
}
