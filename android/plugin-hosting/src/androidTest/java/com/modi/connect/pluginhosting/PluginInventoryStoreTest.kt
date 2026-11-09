package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.modi.connect.core.plugins.PluginId
import org.json.JSONObject
import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.MessageDigest
import java.util.UUID
import java.util.zip.ZipEntry
import java.util.zip.ZipOutputStream

@RunWith(AndroidJUnit4::class)
class PluginInventoryStoreTest {
    @Test fun approvedEvidenceAndDisabledIntentSurviveReopenButNewRulesDoNotInheritApproval() = fixture { store, root ->
        val prepared = store.prepare(packageBytes(), source)
        val review = PackageRiskReview(prepared.packageSnapshot.sha256, "rule.1", "metadata-only", PackageRiskStatus.RiskDetected, listOf("warning"))
        store.recordDecision(prepared, review, PackageRiskApproval.acknowledge(review)); store.commitSelection(prepared, null)
        assertTrue(store.desiredEnabled(id)); store.setDesiredEnabled(id, prepared.packageSnapshot.sha256, false)
        val reopened = PluginInventoryStore(root, "android-dex")
        assertEquals(listOf(id), reopened.selectionIds()); assertFalse(reopened.desiredEnabled(id)); assertTrue(reopened.hasCurrentApproval(id, review))
        assertFalse(reopened.hasCurrentApproval(id, PackageRiskReview(prepared.packageSnapshot.sha256, "rule.2", "metadata-only", PackageRiskStatus.RiskDetected, listOf("warning"))))
        File(root, "decisions/${id.value}.json").writeText("{broken")
        assertThrows(Exception::class.java) { reopened.desiredEnabled(id) }
        assertNotNull(reopened.readSelectedPackage(id))
    }
    @Test fun uninstallPreservesOwnerBindingSoOtherPublisherCannotTakeRetainedData() = fixture { store, _ ->
        val old = store.prepare(packageBytes(), source); store.commitSelection(old, null)
        val data = store.dataDirectory(id); File(data, "private.json").writeText("retained")
        store.removeSelection(id, old.packageSnapshot.sha256)
        assertThrows(IllegalArgumentException::class.java) { store.prepare(packageBytes("0.2.0", "other.publisher"), source) }
        assertEquals("retained", File(data, "private.json").readText())
    }
    @Test fun committedJournalMustMatchTheVerifiedSelection() = fixture { store, _ ->
        val prepared = store.prepare(packageBytes(), source); store.commitSelection(prepared, null)
        store.writeOperation(PluginInstallOperation(1, id.value, null, "a".repeat(64), PluginInstallStage.Committed))
        assertThrows(IllegalStateException::class.java) { store.readOperation(id) }
        assertNotNull(store.readSelectedPackage(id)) // Keep bytes and recovery evidence, never silently repair.
    }
    private val source = PluginSource.parse("https://github.com/community/plugin")
    private val id = PluginId.parse("community.test")
    private fun fixture(body: (PluginInventoryStore, File) -> Unit) {
        val root = File(InstrumentationRegistry.getInstrumentation().targetContext.filesDir, "inventory-test-${UUID.randomUUID()}")
        try { body(PluginInventoryStore(root, "android-dex"), root) }
        finally {
            check(root.parentFile?.canonicalFile == InstrumentationRegistry.getInstrumentation().targetContext.filesDir.canonicalFile)
            check(root.name.startsWith("inventory-test-")); root.deleteRecursively()
        }
    }
    @Test fun preparationDoesNotSelectAndReopenValidatesBytes() = fixture { store, root ->
        val prepared = store.prepare(packageBytes(), source)
        assertNull(store.readSelection(id))
        store.commitSelection(prepared, null)
        val recovered = PluginInventoryStore(root, "android-dex").readSelectedPackage(id)
        assertEquals(prepared.packageSnapshot.sha256, recovered!!.packageSnapshot.sha256)
        assertTrue(store.dataDirectory(id).isDirectory)
    }
    @Test fun interruptedPreparationAndStaleCommitKeepPreviousSelection() = fixture { store, root ->
        val old = store.prepare(packageBytes(), source); store.commitSelection(old, null)
        val next = store.prepare(packageBytes("0.2.0"), source)
        val recovered = PluginInventoryStore(root, "android-dex")
        assertEquals(old.packageSnapshot.sha256, recovered.readSelection(id)!!.packageSha256)
        assertThrows(IllegalStateException::class.java) { recovered.commitSelection(next, null) }
        recovered.commitSelection(next, old.packageSnapshot.sha256)
        assertEquals(next.packageSnapshot.sha256, recovered.readSelectedPackage(id)!!.packageSnapshot.sha256)
    }
    @Test fun publisherAndSourceCannotReplaceExistingSelection() = fixture { store, _ ->
        val old = store.prepare(packageBytes(), source); store.commitSelection(old, null)
        assertThrows(IllegalArgumentException::class.java) { store.prepare(packageBytes("0.2.0"), PluginSource.parse("https://github.com/other/plugin")) }
        assertThrows(IllegalArgumentException::class.java) { store.prepare(packageBytes("0.2.0", "other.publisher"), source) }
    }
    @Test fun corruptArchiveOrSelectionDoesNotBecomeEmptyOrLoadable() = fixture { store, root ->
        val old = store.prepare(packageBytes(), source); store.commitSelection(old, null)
        File(old.inventoryDirectory, "package.zip").appendText("changed")
        assertThrows(IllegalArgumentException::class.java) { store.readSelectedPackage(id) }
        File(root, "selected/community.test.json").writeText("{broken")
        assertThrows(IllegalArgumentException::class.java) { store.readSelection(id) }
    }
    @Test fun extraAndTraversingEntriesOrWrongHashAreRejected() {
        for (extra in listOf("../escape.json", "extra.ps1")) {
            val bytes = zip("0.1.0", extra = extra)
            assertThrows(IllegalArgumentException::class.java) { VerifiedPluginPackage.read(bytes, hash(bytes), "android-dex") }
        }
        val bytes = zip("0.1.0")
        assertThrows(IllegalArgumentException::class.java) { VerifiedPluginPackage.read(bytes, "0".repeat(64), "android-dex") }
    }
    @Test fun linksInsideOwnedStoreCannotRedirectWrites() = fixture { store, root ->
        val outside = File(root, "sentinel"); check(outside.mkdir())
        val sentinel = File(outside, "keep.txt"); sentinel.writeText("preserved")
        val link = File(root, "inventories/community.test")
        java.nio.file.Files.createSymbolicLink(link.toPath(), outside.toPath())
        try {
            assertThrows(IllegalArgumentException::class.java) { store.prepare(packageBytes(), source) }
            assertEquals("preserved", sentinel.readText())
        } finally { java.nio.file.Files.delete(link.toPath()) }
    }
    private fun packageBytes(version: String = "0.1.0", publisher: String = "community.publisher"): VerifiedPluginPackage {
        val bytes = zip(version, publisher)
        return VerifiedPluginPackage.read(bytes, hash(bytes), "android-dex")
    }
    private fun zip(version: String, publisher: String = "community.publisher", extra: String? = null): ByteArray {
        val payload = "{\"value\":42}".toByteArray()
        val manifest = JSONObject().put("schemaVersion", 1).put("id", id.value).put("publisher", publisher)
            .put("version", version).put("apiRange", "*").put("platform", "android-dex")
            .put("roles", JSONArray().put("business")).put("deployment", "single-end")
            .put("entry", JSONObject().put("assembly", "test-local").put("type", "test.local.Plugin"))
            .put("files", JSONArray().put(JSONObject().put("path", "value.json").put("size", payload.size).put("sha256", hash(payload))))
        val result = ByteArrayOutputStream()
        ZipOutputStream(result).use { zip ->
            zip.putNextEntry(ZipEntry("plugin.json")); zip.write(manifest.toString().toByteArray()); zip.closeEntry()
            zip.putNextEntry(ZipEntry("value.json")); zip.write(payload); zip.closeEntry()
            if (extra != null) { zip.putNextEntry(ZipEntry(extra)); zip.write(payload); zip.closeEntry() }
        }
        return result.toByteArray()
    }
    private fun hash(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
}
