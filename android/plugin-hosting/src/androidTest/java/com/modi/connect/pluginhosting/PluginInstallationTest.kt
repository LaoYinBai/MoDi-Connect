package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.util.UUID
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream
import okhttp3.*
import okhttp3.ResponseBody.Companion.toResponseBody

@RunWith(AndroidJUnit4::class)
class PluginInstallationTest {
    @Test fun remoteSourceReviewDoesNotExecuteBeforeBoundConfirmation() = sourceReview(false)
    @Test fun revokedScopedReviewCannotExecuteThroughRawConfirmationPort() = sourceReview(true)
    private fun sourceReview(revoke: Boolean) = runBlocking {
        fixture { store, host, make ->
            val probe = Probe(); val prepared = store.prepare(make("0.1.0"), source)
            val bytes = File(prepared.inventoryDirectory, "package.zip").readBytes()
            val metadata = JSONObject().put("tag_name", "v0.1.0").put("draft", false).put("assets", JSONArray().put(
                JSONObject().put("name", "modi-plugin-android-dex.zip").put("browser_download_url", "https://example.org/plugin.zip")
                    .put("digest", "sha256:${prepared.packageSnapshot.sha256}"))).toString()
            val client = PluginSourceMetadataClient(OkHttpClient.Builder().addInterceptor { chain ->
                require(chain.request().header("Authorization") == null && chain.request().header("Cookie") == null)
                Response.Builder().request(chain.request()).protocol(Protocol.HTTP_1_1).code(200).message("test")
                    .body(if (chain.request().url.host == "api.github.com") metadata.toResponseBody() else bytes.toResponseBody()).build()
            }.build())
            val coordinator = PluginImportCoordinator(store, manager(host, store) { probe }, { packageSnapshot ->
                PackageRiskReview(packageSnapshot.packageSnapshot.sha256, "test.1", "synthetic-only", PackageRiskStatus.NoKnownRisk, emptyList())
            }, sources = client)
            var current = true; val owner = kotlinx.coroutines.Job()
            val review = if (revoke) coordinator.reviewScopedSource(source.identity, { current }, owner) else coordinator.reviewSource(source.identity)
            assertEquals(source.identity, review.source); assertEquals(0, probe.starts); assertNull(store.readSelection(id))
            if (revoke) current = false
            assertEquals(!revoke, coordinator.confirmInstall(review.requestId, true).isSuccess)
            if (revoke) { assertEquals(0, probe.starts); assertNull(store.readSelection(id)) }
            else { assertEquals(1, probe.starts); assertEquals(source.identity, store.readSelection(id)!!.source) }
            owner.cancel()
            coordinator.shutdown(); client.close(); host.shutdown()
        }
    }
    @Test fun reviewDoesNotExecuteAndConfirmationCannotBeReplayed() = runBlocking {
        fixture { store, host, make ->
            val probe = Probe()
            val coordinator = PluginImportCoordinator(store, manager(host, store) { probe }, { prepared ->
                PackageRiskReview(prepared.packageSnapshot.sha256, "test.1", "self-authored-only", PackageRiskStatus.RiskDetected, listOf("warning"))
            })
            val prepared = store.prepare(make("0.1.0"), PluginSource.parse("local:import"))
            val bytes = File(prepared.inventoryDirectory, "package.zip").readBytes()
            val reviewed = coordinator.reviewLocalPackage(bytes)
            bytes.fill(0)
            assertEquals(0, probe.starts); assertNull(store.readSelection(id))
            assertFalse(coordinator.confirmInstall(UUID.randomUUID(), true).isSuccess)
            assertTrue(coordinator.confirmInstall(reviewed.requestId, true).isSuccess)
            assertEquals(1, probe.starts)
            assertFalse(coordinator.confirmInstall(reviewed.requestId, true).isSuccess)
            coordinator.shutdown(); host.shutdown()
        }
    }
    @Test fun dependentPreconditionFailureDoesNotQuarantineUntouchedProvider() = runBlocking {
        fixture { store, host, make ->
            val manager = manager(host, store) { Probe() }; val first = make("0.1.0")
            manager.install(first, source, review(first))
            val dependent = PluginManifest(PluginId.parse("community.dependent"), "test.publisher", "0.1.0", "*",
                roles = listOf(PluginRole.Business), packageDependencies = listOf(PackageDependency(id, "*")))
            host.registerExternal(HostPluginDefinition(dependent, { Probe() })); host.activateExternal(dependent.id)
            assertTrue(runCatching { manager.uninstall(id) }.isFailure)
            assertEquals(PluginInstallStage.Prepared, store.readOperation(id)!!.stage)
            host.deactivateExternal(dependent.id); manager.uninstall(id)
            assertNull(store.readSelection(id)); host.shutdown()
        }
    }
    @Test fun transportRemovalIsQueuedWithoutHotStop() = runBlocking {
        fixture { store, unusedHost, _ ->
            val packageSnapshot = packageSnapshot("0.1.0", "transport")
            store.commitSelection(store.prepare(packageSnapshot, source), null)
            var releases = 0
            val transport = object : IPlugin, com.modi.connect.core.transports.ITransport {
                override val descriptor = com.modi.connect.core.transports.TransportProviderDescriptor(TransportProviderId.parse("community.test"),
                    com.modi.connect.core.transports.TransportDeliveryMode.Message, 1024)
                override suspend fun initialize(context: IPluginContext) { }
                override suspend fun release() { releases++ }
            }
            val host = PluginRuntimeHost(emptyList())
            host.registerExternal(HostPluginDefinition(packageSnapshot.declaration.manifest, { transport })); host.initialize()
            manager(host, store) { transport }.uninstall(id)
            assertEquals(0, releases); assertEquals(PluginRuntimeState.Initialized, host.snapshots.single().state)
            assertNull(store.readSelection(id)); assertEquals(PluginInstallStage.RemovalPendingRestart, store.readOperation(id)!!.stage)
            host.shutdown(); assertEquals(1, releases); unusedHost.shutdown()
        }
    }
    @Test fun stopFailureDoesNotStartCandidateOrAdvanceSelection() = runBlocking {
        fixture { store, host, make ->
            val old = Probe(failRelease = true); val next = Probe()
            val manager = manager(host, store) { if (it.packageSnapshot.declaration.manifest.version == "0.1.0") old else next }
            val first = make("0.1.0"); manager.install(first, source, review(first))
            val second = make("0.2.0")
            assertTrue(runCatching { manager.install(second, source, review(second)) }.isFailure)
            assertEquals(0, next.starts); assertEquals("0.1.0", store.readSelection(id)!!.version)
            assertEquals(PluginInstallStage.StopFailed, store.readOperation(id)!!.stage)
            assertTrue(runCatching { host.shutdown() }.isFailure)
        }
    }
    @Test fun activationFailureCleansNewWithoutRestartingOld() = runBlocking {
        fixture { store, host, make ->
            val old = Probe(); val next = Probe(failInitialize = true)
            val manager = manager(host, store) { if (it.packageSnapshot.declaration.manifest.version == "0.1.0") old else next }
            val first = make("0.1.0"); manager.install(first, source, review(first))
            val second = make("0.2.0")
            assertTrue(runCatching { manager.install(second, source, review(second)) }.isFailure)
            assertEquals(1, old.starts); assertEquals(1, old.releases); assertEquals(1, next.releases)
            assertEquals("0.1.0", store.readSelection(id)!!.version)
            assertEquals(PluginInstallStage.ActivationFailed, store.readOperation(id)!!.stage)
            host.shutdown()
        }
    }
    @Test fun successfulReplacementCommitsLastAndUninstallPreservesData() = runBlocking {
        fixture { store, host, make ->
            val manager = manager(host, store) { Probe() }
            val first = make("0.1.0"); manager.install(first, source, review(first))
            val next = make("0.2.0"); manager.install(next, source, review(next))
            assertEquals("0.2.0", store.readSelection(id)!!.version)
            assertEquals(PluginInstallStage.Committed, store.readOperation(id)!!.stage)
            val data = store.dataDirectory(id); File(data, "keep.txt").writeText("keep")
            manager.uninstall(id)
            assertNull(store.readSelection(id)); assertEquals("keep", File(data, "keep.txt").readText())
            assertEquals(PluginInstallStage.Uninstalled, store.readOperation(id)!!.stage)
            host.shutdown()
        }
    }
    @Test fun unfinishedJournalNeverResumesCandidateAutomatically() = runBlocking {
        fixture { store, host, make ->
            val old = make("0.1.0"); store.commitSelection(store.prepare(old, source), null)
            val next = make("0.2.0")
            store.writeOperation(PluginInstallOperation(1, id.value, old.sha256, next.sha256, PluginInstallStage.Activating))
            var calls = 0; val manager = manager(host, store) { calls++; Probe() }
            assertTrue(runCatching { manager.install(next, source, review(next)) }.exceptionOrNull() is PluginRecoveryRequiredException)
            assertEquals(0, calls); assertEquals("0.1.0", store.readSelection(id)!!.version)
            host.shutdown()
        }
    }
    private val id = PluginId.parse("community.test")
    private val source = PluginSource.parse("https://github.com/community/plugin")
    private fun review(packageSnapshot: VerifiedPluginPackage) = PackageRiskReview(packageSnapshot.sha256, "test.1", "self-authored-fixture", PackageRiskStatus.NoKnownRisk, emptyList())
    private fun manager(host: PluginRuntimeHost, store: PluginInventoryStore, create: (PreparedPluginPackage) -> IPlugin) =
        PluginInstallationManager(host, store, { }, { HostPluginDefinition(it.packageSnapshot.declaration.manifest, { create(it) }) })
    private suspend fun fixture(body: suspend (PluginInventoryStore, PluginRuntimeHost, (String) -> VerifiedPluginPackage) -> Unit) {
        val parent = InstrumentationRegistry.getInstrumentation().targetContext.filesDir
        val root = File(parent, "installation-test-${UUID.randomUUID()}")
        val host = PluginRuntimeHost(emptyList()); host.initialize()
        try { body(PluginInventoryStore(root, "android-dex"), host) { version -> packageSnapshot(version) } }
        finally { check(root.parentFile!!.canonicalFile == parent.canonicalFile); root.deleteRecursively() }
    }
    private fun packageSnapshot(version: String, role: String = "business"): VerifiedPluginPackage {
        val payload = "{}".toByteArray()
        val manifest = JSONObject().put("schemaVersion", 1).put("id", id.value).put("publisher", "community.publisher")
            .put("version", version).put("apiRange", "*").put("platform", "android-dex").put("roles", JSONArray().put(role))
            .put("deployment", "single-end").put("entry", JSONObject().put("assembly", "test-local").put("type", "test.local.Plugin"))
            .put("files", JSONArray().put(JSONObject().put("path", "value.json").put("size", payload.size).put("sha256", VerifiedPluginPackage.digest(payload))))
        val output = ByteArrayOutputStream()
        ZipOutputStream(output).use { zip ->
            zip.putNextEntry(ZipEntry("plugin.json")); zip.write(manifest.toString().toByteArray()); zip.closeEntry()
            zip.putNextEntry(ZipEntry("value.json")); zip.write(payload); zip.closeEntry()
        }
        val bytes = output.toByteArray()
        return VerifiedPluginPackage.read(bytes, VerifiedPluginPackage.digest(bytes), "android-dex")
    }
    private class Probe(val failRelease: Boolean = false, val failInitialize: Boolean = false) : IPlugin {
        var starts = 0; var releases = 0
        override suspend fun initialize(context: IPluginContext) { starts++; if (failInitialize) throw IOException("fixture activation failure") }
        override suspend fun release() { releases++; if (failRelease) throw IOException("fixture cleanup failure") }
    }
}
