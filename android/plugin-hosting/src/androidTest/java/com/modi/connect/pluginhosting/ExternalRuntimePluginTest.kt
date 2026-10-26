package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import org.junit.Assume.assumeTrue
import org.junit.runner.RunWith
import java.security.MessageDigest
import java.util.concurrent.atomic.AtomicInteger
import java.io.ByteArrayOutputStream
import java.io.File
import java.util.UUID
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream
import org.json.JSONObject
import org.json.JSONArray

@RunWith(AndroidJUnit4::class)
class ExternalRuntimePluginTest {
    @Test fun actualExternalDexUsesRuntimeServicesAndIndependentBusinessOwners() = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val bytes = instrumentation.context.assets.open("probe/plugin.jar").use { it.readBytes() }
        exerciseExternalRuntime(bytes)
    }

    @Test fun preP05FrozenDexRunsWithoutRecompilationOnCurrentHost() = runBlocking {
        // An optional external recovery artifact, never regenerated as part of this test APK.
        val path = InstrumentationRegistry.getArguments().getString("frozenDexPath")
        assumeTrue("Supply the archived pre-P05 DEX to run binary compatibility admission", path != null)
        val bytes = File(checkNotNull(path)).readBytes()
        assertEquals("624859cd9f9d0dc1f0d7f6e7dc8b6383dd13c063c626ceb6cde57fa97bc749ad",
            MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) })
        exerciseExternalRuntime(bytes)
    }

    private suspend fun exerciseExternalRuntime(bytes: ByteArray) {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val entry = "com.modi.probe.local.OwnedLocalProbePlugin"
        assertThrows(ClassNotFoundException::class.java) { Class.forName(entry, false, IPlugin::class.java.classLoader) }
        val external = PluginManifest(PluginId.parse("test.runtime-local"), "test.publisher", "0.0.1", "*",
            roles = listOf(PluginRole.Business), serviceDependencies = listOf(ServiceDependency(CapabilityId.parse("test.events"), "*")))
        val sha = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
        var loaded: LoadedDexPlugin? = null
        val profile = File(instrumentation.targetContext.filesDir, "installed-runtime-${UUID.randomUUID()}")
        val declaration = JSONObject().put("schemaVersion", 1).put("id", external.id.value).put("publisher", external.publisher)
            .put("version", external.version).put("apiRange", "*").put("platform", "android-dex").put("deployment", "single-end")
            .put("roles", JSONArray().put("business")).put("entry", JSONObject().put("assembly", "local-probe").put("type", entry))
            .put("serviceDependencies", JSONArray().put(JSONObject().put("capabilityId", "test.events").put("contractRange", "*")))
            .put("files", JSONArray().put(JSONObject().put("path", "plugin.jar").put("size", bytes.size).put("sha256", sha)))
        val output = ByteArrayOutputStream()
        ZipOutputStream(output).use { zip ->
            zip.putNextEntry(ZipEntry("plugin.json")); zip.write(declaration.toString().toByteArray()); zip.closeEntry()
            zip.putNextEntry(ZipEntry("plugin.jar")); zip.write(bytes); zip.closeEntry()
        }
        val archive = output.toByteArray()
        val packageSnapshot = VerifiedPluginPackage.read(archive, VerifiedPluginPackage.digest(archive), "android-dex")
        val count = AtomicInteger()
        val capability = CapabilityId.parse("test.events")
        val core = PluginManifest(PluginId.parse("core.events"), "test.publisher", "0.0.1", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(capability, "0.1.0")))
        val host = PluginRuntimeHost(listOf(HostPluginDefinition(core, { object : IPlugin, IServicePlugin {
            override suspend fun initialize(context: IPluginContext) { }
            override suspend fun release() { }
            override fun registerServices(publisher: IServicePublisher) {
                publisher.publish(capability, Runnable::class.java) { Runnable { count.incrementAndGet() } }
            }
        } })))
        try {
            host.initialize()
            val store = PluginInventoryStore(profile, "android-dex")
            val source = PluginSource.parse("https://github.com/community/runtime-probe")
            val preparedReview = store.prepare(packageSnapshot, source)
            val riskReview = DexPackageRiskReviewer.review(instrumentation.targetContext, preparedReview)
            assertEquals(PackageRiskStatus.NoKnownRisk, riskReview.status)
            assertTrue(riskReview.coverage.contains("malware-scan:not-performed"))
            assertFalse(riskReview.provesMaliciousCodeIsolation)
            val policy = PluginAdmissionPolicy("0.1.0", listOf(core), setOf(core.id), emptySet(), emptySet())
            val manager = PluginInstallationManager(host, store, { require(policy.check(it.packageSnapshot.declaration.manifest).isEmpty()) }, { prepared ->
                val code = File(prepared.inventoryDirectory, "payload/plugin.jar").readBytes()
                HostPluginDefinition(prepared.packageSnapshot.declaration.manifest, {
                    DexPluginLoader.load(instrumentation.targetContext, external.id, external.version, code, sha, entry)
                        .also { loaded = it }.plugin
                }, { loaded!!.releaseImplementation() }, { loaded!!.release() })
            })
            manager.install(packageSnapshot, source, riskReview)
            val plugin = loaded!!.plugin
            assertEquals(1, count.get())
            assertNotSame(IPlugin::class.java.classLoader, plugin.javaClass.classLoader)
            assertEquals("private-probe-v1", plugin.javaClass.getMethod("getDependencyIdentity").invoke(plugin))
            val first = host.createBusiness(external.id, BusinessScope.Local)
            val second = host.createBusiness(external.id, BusinessScope.Local)
            first.start(); second.start(); first.stop()
            assertEquals(BusinessInstanceState.Running, second.snapshot.state)
            assertEquals(1, plugin.javaClass.getMethod("getCleanupCount").invoke(plugin))
            manager.uninstall(external.id)
            assertEquals(BusinessInstanceState.Stopped, second.snapshot.state)
            assertEquals(2, plugin.javaClass.getMethod("getCleanupCount").invoke(plugin))
            assertThrows(IllegalStateException::class.java) { loaded!!.plugin }
            assertNull(store.readSelection(external.id))
            assertTrue(runCatching { first.start() }.isFailure)
        } finally {
            host.shutdown()
            check(profile.parentFile!!.canonicalFile == instrumentation.targetContext.filesDir.canonicalFile)
            profile.deleteRecursively()
        }
    }
}
