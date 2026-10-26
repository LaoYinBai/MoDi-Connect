package com.modi.connect.core.plugins

import com.modi.connect.core.connectivity.PeerId
import org.junit.Assert.*
import org.junit.Test

class PluginIdentityScopeTest {
    @Test
    fun `identity is canonical stable and not a repository URL`() {
        listOf("community.echo", "third-party.wan-v2", "zigbee").forEach { value ->
            assertEquals(value, PluginId.parse(value).value)
            assertEquals(PluginId.parse(value), PluginId.parse(value))
        }
        listOf("", " ../audio", "../audio", "https://github.com/owner/repo",
            "Display Name", "Community.Echo", "community..echo").forEach { value ->
            assertNull(PluginId.tryParse(value))
            assertThrows(IllegalArgumentException::class.java) { PluginId.parse(value) }
        }
    }

    @Test
    fun `provider and capability identities are open to new kinds`() {
        assertEquals("community.wan", TransportProviderId.parse("community.wan").value)
        assertEquals("community.sensor.read", CapabilityId.parse("community.sensor.read").value)
    }

    @Test
    fun `identity length and missing value are validated`() {
        assertNull(PluginId.tryParse(null))
        assertNull(PluginId.tryParse("a".repeat(129)))
        assertNotNull(PluginId.tryParse("a".repeat(128)))
    }

    @Test
    fun `local scope does not require a fake peer or session`() {
        val scope: BusinessScope = BusinessScope.Local
        assertSame(BusinessScope.Local, scope)
    }

    @Test
    fun `peer scopes preserve separate immutable targets`() {
        val first = BusinessScope.forPeer(PeerId.parse("device-a"))
        val second = BusinessScope.forPeer(PeerId.parse("device-b"))
        assertEquals(PeerId.parse("device-a"), first.peerId)
        assertEquals(first, BusinessScope.forPeer(PeerId.parse("device-a")))
        assertNotEquals(first, second)
    }
}
