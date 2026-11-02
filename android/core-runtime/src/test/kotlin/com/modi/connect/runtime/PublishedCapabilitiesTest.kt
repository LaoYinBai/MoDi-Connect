package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

interface IPublicationValue { fun value(): Int }
class PublishedCapabilitiesTest {
    @Test fun `announcement uses live publication and contract not package version or static claim`() = runBlocking {
        val capability = CapabilityId.parse("business.test.ready"); val provider = Provider(capability)
        val declaration = PluginManifest(PluginId.parse("test.versioned-capability"), "test", "9.4.3", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")), providedCapabilities = listOf(CapabilityId.parse("static.claim")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(declaration, { provider })))
        assertTrue(host.getPublishedCapabilities().isEmpty()); host.initialize()
        val announced = host.getPublishedCapabilities().single(); assertEquals(capability, announced.capabilityId); assertEquals("0.1.0", announced.contractVersion)
        provider.registration.release(); assertTrue(host.getPublishedCapabilities().isEmpty()); host.shutdown()
    }
    private class Provider(private val capability: CapabilityId) : IPlugin, IServicePlugin {
        lateinit var registration: IServiceRegistration
        override suspend fun initialize(context: IPluginContext) { }
        override suspend fun release() { }
        override fun registerServices(publisher: IServicePublisher) {
            registration = publisher.publish(capability, IPublicationValue::class.java) { object : IPublicationValue { override fun value() = 42 } }
        }
    }
}
