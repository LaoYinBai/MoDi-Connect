package com.modi.connect.transports.lan

import com.modi.connect.core.connectivity.TransportEndpoint
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant
import java.time.Duration

class LanServiceObservationsTest {
    @Test fun `refresh retains unexpired metadata and expiry keeps pending lookup valid`(): Unit = runBlocking {
        var now = Instant.EPOCH; val observations = LanServiceObservations({ now }); val epoch = observations.openEpoch()
        epoch.beginLookup("one").resolve(TransportEndpoint.parse("udp://127.0.0.1:1234"), "Phone", Duration.ofSeconds(2))
        val refresh = epoch.beginLookup("one")
        assertEquals(1, observations.discover().size)
        now = now.plusSeconds(3); assertTrue(observations.discover().isEmpty())
        assertTrue(refresh.resolve(TransportEndpoint.parse("udp://127.0.0.1:1235"), "Phone", Duration.ofMinutes(1)))
        assertEquals("udp://127.0.0.1:1235", observations.discover().single().endpoint.value); epoch.close()
    }
    @Test fun `lost service and stopped epoch cannot be resurrected by late resolution`(): Unit = runBlocking {
        val observations = LanServiceObservations(); val epoch = observations.openEpoch(); val old = epoch.beginLookup("one"); epoch.lost("one")
        assertFalse(old.resolve(TransportEndpoint.parse("udp://127.0.0.1:1234"), "Phone", Duration.ofMinutes(1)))
        val next = epoch.beginLookup("one"); epoch.close(); val fresh = observations.openEpoch()
        assertFalse(next.resolve(TransportEndpoint.parse("udp://127.0.0.1:1234"), "Phone", Duration.ofMinutes(1))); assertTrue(observations.discover().isEmpty()); fresh.close()
    }
    @Test fun `same name services separate and stale lookup cannot replace latest`(): Unit = runBlocking {
        val observations = LanServiceObservations(); val epoch = observations.openEpoch(); val old = epoch.beginLookup("one"); val current = epoch.beginLookup("one"); val other = epoch.beginLookup("two")
        assertTrue(current.resolve(TransportEndpoint.parse("udp://127.0.0.1:1234"), "Phone", Duration.ofMinutes(1)))
        assertTrue(other.resolve(TransportEndpoint.parse("udp://127.0.0.1:1235"), "Phone", Duration.ofMinutes(1)))
        assertFalse(old.resolve(TransportEndpoint.parse("udp://127.0.0.1:9999"), "Phone", Duration.ofMinutes(1)))
        assertEquals(2, observations.discover().size); epoch.close()
    }
    @Test fun `expiry and bounded epoch never perform a connection`(): Unit = runBlocking {
        var now = Instant.EPOCH; val observations = LanServiceObservations({ now }, 2); val epoch = observations.openEpoch()
        epoch.beginLookup("one").resolve(TransportEndpoint.parse("udp://127.0.0.1:1234"), null, Duration.ofSeconds(2))
        epoch.beginLookup("two"); assertThrows(IllegalStateException::class.java) { epoch.beginLookup("three") }
        now = now.plusSeconds(3); assertTrue(observations.discover().isEmpty()); epoch.close(); observations.openEpoch().also { it.beginLookup("three"); it.close() }
    }
}
