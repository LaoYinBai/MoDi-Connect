package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import java.net.URLClassLoader
import org.junit.Assert.*
import org.junit.Test

class ApprovedProtocolPluginTest {
    @Test fun `missing protocol classes are reported without stopping core bootstrap`() = runBlocking {
        val type = ApprovedProtocolPlugin::class.java
        val loader = object : URLClassLoader(arrayOf(type.protectionDomain.codeSource.location), type.classLoader) {
            override fun loadClass(name: String, resolve: Boolean): Class<*> {
                if (name.startsWith("com.modi.protocol.") || name.startsWith("cn.modiconnect.protocol.")) {
                    throw ClassNotFoundException(name)
                }
                if (name != ApprovedProtocolMetadata::class.java.name && name != type.name && !name.startsWith(type.name + "$")) {
                    return super.loadClass(name, resolve)
                }
                return synchronized(getClassLoadingLock(name)) {
                    val loaded = findLoadedClass(name) ?: findClass(name)
                    if (resolve) resolveClass(loaded)
                    loaded
                }
            }
        }
        loader.use {
            val plugin = it.loadClass(type.name).getDeclaredConstructor().newInstance() as IPlugin
            val host = PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin })))
            host.initialize()
            assertTrue(host.coreBootstrapSucceeded)
            val protocol = plugin as IProtocolControl
            val status = protocol.getSnapshot()
            assertEquals(PluginFailureCode.Incompatible, status.failure?.code)
            assertEquals("APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED", status.failure?.diagnostic)
            assertTrue(status.supportedFeatures.isEmpty())
            val usage = ByteUsage(host.snapshots.single().instanceId)
            val failure = runCatching { protocol.openSession(usage.binding, usage) }.exceptionOrNull()
            assertEquals(status.failure?.diagnostic, (failure as ProtocolCapabilityUnavailableException).code)
            assertEquals(0, usage.sends + usage.reads + usage.releases)
            host.shutdown()
        }
    }

    @Test fun `status facade does not expose native protocol control and revokes with its reader`() = runBlocking {
        val plugin = ApprovedProtocolPlugin(); var status: IProtocolStatus? = null
        val id = PluginId.parse("test.protocol-reader")
        val reader = object : IPlugin {
            override suspend fun initialize(context: IPluginContext) {
                status = context.services.acquire(CapabilityId.parse("protocol.status"), IProtocolStatus::class.java).service
            }
            override suspend fun release() = Unit
        }
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin })))
        host.registerExternal(HostPluginDefinition(PluginManifest(id, "test.publisher", "0.1.0", "^0.1.8", roles = listOf(PluginRole.Business),
            serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("protocol.status"), "^0.1.0"))), { reader }))
        host.initialize(); host.activateExternal(id)
        assertEquals(ApprovedProtocolMetadata.version, status!!.getSnapshot().artifactVersion); assertFalse(status is IHostControl)
        host.deactivateExternal(id)
        assertTrue(runCatching { status!!.getSnapshot() }.exceptionOrNull() is ServiceAccessException)
        host.shutdown()
    }
    @Test fun `approved binary links but cannot authenticate or grant a nextcore channel`() = runBlocking {
        val plugin = ApprovedProtocolPlugin(); val host = PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin })))
        host.initialize()
        assertTrue(host.coreBootstrapSucceeded)
        val status = plugin.getSnapshot()
        assertEquals(ApprovedProtocolMetadata.version, status.artifactVersion)
        assertEquals(40, status.sourceCommit.length)
        if (ApprovedProtocolMetadata.version == "0.1.1") {
            assertEquals("310b3342525c97967da9b9d487c1d815601d30be9e00b24890d335b203383236", status.vectorSha256)
        } else {
            assertEquals(listOf("protocol.native-abi1", "protocol.invitation-preview"), status.supportedFeatures.map { it.capabilityId.value })
        }
        assertTrue(status.supportedFeatures.none { it.capabilityId.value == "protocol.peer-binding" })
        val usage = ByteUsage(host.snapshots.single().instanceId)
        assertFalse(plugin.isCurrentAuthenticated(usage.binding))
        val error = runCatching { plugin.openSession(usage.binding, usage) }.exceptionOrNull()
        assertTrue("$error", error is ProtocolCapabilityUnavailableException)
        assertEquals("APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION", (error as ProtocolCapabilityUnavailableException).code)
        assertEquals(0, usage.sends + usage.reads + usage.releases)
        usage.release(); assertEquals(1, usage.releases); host.shutdown()
    }
    @Test fun `wrong peer or generation cannot touch another byte usage`() = runBlocking {
        val plugin = ApprovedProtocolPlugin(); val host = PluginRuntimeHost(listOf(HostPluginDefinition(ApprovedProtocolPlugin.declaration, { plugin })))
        host.initialize(); val usage = ByteUsage(host.snapshots.single().instanceId)
        assertTrue(runCatching { plugin.openSession(usage.binding.copy(expectedPeer = PeerId.parse("unrelated")), usage) }.exceptionOrNull() is IllegalArgumentException)
        assertTrue(runCatching { plugin.openSession(usage.binding.copy(connectionGeneration = ExecutionGeneration.from(2)), usage) }.exceptionOrNull() is IllegalArgumentException)
        val other = ByteUsage(PluginInstanceId.new())
        assertTrue(runCatching { plugin.openSession(other.binding, other) }.exceptionOrNull() is IllegalArgumentException)
        assertEquals(0, usage.sends + usage.reads + usage.releases); host.shutdown()
    }
    @Test fun `old profile refuses invitations without legacy fallback`() = runBlocking {
        val plugin = ApprovedProtocolPlugin(); val scope = OwnedResourceScope()
        assertTrue(runCatching { plugin.createInvitation(PeerId.parse("local"), emptyList(), java.time.Instant.now().plusSeconds(60), scope) }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        assertTrue(runCatching { plugin.readInvitation("old-or-untrusted-presentation") }.exceptionOrNull() is ProtocolCapabilityUnavailableException)
        scope.stop()
    }
    @Test fun `session configuration encodes explicit grant version and rejects zero`() {
        val peer = ByteArray(32) { 1 }
        val remote = ByteArray(32) { 2 }
        val id = ByteArray(16) { 3 }
        val key = ByteArray(32) { 4 }
        val grant = ByteArray(16) { 5 }
        assertTrue(runCatching {
            ProtocolHostSessionConfiguration.encode(false, 4, 1, peer, remote, id, id, id, key, key, grant, id, grantVersion = 0)
        }.exceptionOrNull() is IllegalArgumentException)
        val encodedDefault = ProtocolHostSessionConfiguration.encode(false, 4, 1, peer, remote, id, id, id, key, key, grant, id)
        val encodedRevision = ProtocolHostSessionConfiguration.encode(false, 4, 1, peer, remote, id, id, id, key, key, grant, id, grantVersion = 7L)
        assertEquals(1L, java.nio.ByteBuffer.wrap(encodedDefault, encodedDefault.size - 26, 8).order(java.nio.ByteOrder.LITTLE_ENDIAN).long)
        assertEquals(7L, java.nio.ByteBuffer.wrap(encodedRevision, encodedRevision.size - 26, 8).order(java.nio.ByteOrder.LITTLE_ENDIAN).long)
    }
    private class ByteUsage(override val ownerId: PluginInstanceId) : IProtocolConnectionUsage {
        override val binding = ProtocolSessionBinding(PeerId.parse("local"), PeerId.parse("remote"), SessionId.parse("session"), ConnectionId.new(), ExecutionGeneration.from(1))
        override val descriptor = TransportProviderDescriptor(TransportProviderId.parse("community.test"), TransportDeliveryMode.Message, 4096)
        override val isActive get() = releases == 0
        var sends = 0; var reads = 0; var releases = 0
        override suspend fun send(bytes: ByteArray): TransportSendReceipt { sends++; return TransportSendReceipt(bytes.size) }
        override fun receive(): Flow<ByteArray> = flow { reads++ }
        override suspend fun release() { releases++ }
    }
}
