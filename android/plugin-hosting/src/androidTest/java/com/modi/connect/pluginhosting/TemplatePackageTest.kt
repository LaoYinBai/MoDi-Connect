package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.*
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.runtime.*
import java.io.File
import java.util.UUID
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class TemplatePackageTest {
    @Test fun standaloneSdkPackagesUseActualInventoryHostAndOwnerLifecycle() = runBlocking {
        val input = InstrumentationRegistry.getArguments().getString("templatePackagesPath")
        assumeTrue("Supply independently built template ZIPs for SDK consumer admission", input != null)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val profile = File(context.filesDir, "sdk-templates-${UUID.randomUUID()}")
        val host = PluginRuntimeHost(emptyList())
        val admitted = mutableListOf<PluginManifest>()
        val loads = mutableMapOf<PluginId, LoadedDexPlugin>()
        try {
            host.initialize()
            val store = PluginInventoryStore(profile, "android-dex")
            val source = PluginSource.parse("https://github.com/community/sdk-samples")
            val manager = PluginInstallationManager(host, store, { prepared ->
                check(PluginAdmissionPolicy(PluginApiMetadata.version, admitted, emptySet(), emptySet(), emptySet())
                    .check(prepared.packageSnapshot.declaration.manifest).isEmpty())
            }, { prepared ->
                val declaration = prepared.packageSnapshot.declaration
                val code = File(prepared.inventoryDirectory, "payload/plugin.jar").readBytes()
                HostPluginDefinition(declaration.manifest, {
                    DexPluginLoader.load(context, declaration.manifest.id, declaration.manifest.version, code,
                        VerifiedPluginPackage.digest(code), declaration.entryType).also { loads[declaration.manifest.id] = it }.plugin
                }, { loads.getValue(declaration.manifest.id).releaseImplementation() }, { loads.getValue(declaration.manifest.id).release() })
            })
            for (name in listOf("provider", "local", "peer")) {
                val bytes = File(checkNotNull(input), "$name.zip").readBytes()
                val pkg = VerifiedPluginPackage.read(bytes, VerifiedPluginPackage.digest(bytes), "android-dex")
                assertEquals(PluginId.parse("sample.$name"), pkg.declaration.manifest.id)
                val prepared = store.prepare(pkg, source)
                manager.install(pkg, source, DexPackageRiskReviewer.review(context, prepared))
                admitted.add(pkg.declaration.manifest)
            }
            val first = host.createBusiness(PluginId.parse("sample.local"), BusinessScope.Local)
            val second = host.createBusiness(PluginId.parse("sample.local"), BusinessScope.Local)
            first.start(); second.start(); first.stop()
            assertEquals(BusinessInstanceState.Running, second.snapshot.state)
            var called = false
            val consumer = PluginManifest(PluginId.parse("sample.consumer"), "sample.publisher", "0.1.0", "^0.1.0",
                roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("sample.events"), "^0.1.0")))
            host.registerExternal(HostPluginDefinition(consumer, { object : IPlugin {
                override suspend fun initialize(context: IPluginContext) {
                    val lease = context.services.acquire(CapabilityId.parse("sample.events"), Runnable::class.java)
                    try { lease.service.run(); called = true } finally { lease.release() }
                }
                override suspend fun release() = Unit
            } }))
            host.activateExternal(consumer.id); assertTrue(called); host.deactivateExternal(consumer.id)
            val peer = host.createBusiness(PluginId.parse("sample.peer"), BusinessScope.forPeer(PeerId.parse("sample-remote")))
            val failure = runCatching { peer.start() }.exceptionOrNull()
            assertTrue(
                failure is UnsupportedOperationException ||
                    failure is ServiceAccessException ||
                    failure is com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException
            )
            peer.stop()
            for (name in listOf("local", "peer", "provider")) manager.uninstall(PluginId.parse("sample.$name"))
            assertEquals(BusinessInstanceState.Stopped, second.snapshot.state)
        } finally {
            host.shutdown()
            check(profile.parentFile!!.canonicalFile == context.filesDir.canonicalFile)
            profile.deleteRecursively()
        }
    }
}
