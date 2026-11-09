package com.modi.connect.pluginhosting

import android.util.AtomicFile
import android.util.JsonReader
import android.util.JsonToken
import com.modi.connect.core.plugins.PluginId
import org.json.JSONObject
import java.io.File
import java.io.ByteArrayOutputStream
import java.io.StringReader
import java.nio.channels.FileChannel
import java.nio.file.Files
import java.nio.file.StandardOpenOption
import java.security.MessageDigest
import java.util.UUID

data class PluginSelection(val schemaVersion: Int, val id: String, val version: String, val publisher: String,
    val source: String, val packageSha256: String)
enum class PluginInstallStage { Prepared, Stopping, Activating, Committed, PendingRestart, StopFailed, ActivationFailed, CleanupFailed, Uninstalled, OldStopped, ReadyToCommit, ReadyToRemove, RemovalPendingRestart }
data class PluginInstallOperation(val schemaVersion: Int, val id: String, val previousHash: String?, val candidateHash: String, val stage: PluginInstallStage)
class PreparedPluginPackage internal constructor(val packageSnapshot: VerifiedPluginPackage, val source: PluginSource,
    val inventoryDirectory: File)

/** Host-only store, not exposed as arbitrary paths to plugins. Preparation never selects/executes code. */
class PluginInventoryStore(root: File, private val platform: String) {
    // The host chooses the root. Resolve Android's framework-owned /data/user/0 alias once;
    // reject a linked store itself and all links subsequently found under its canonical root.
    private val root = root.absoluteFile.let {
        require(it.name !in listOf("", ".", "..") && !Files.isSymbolicLink(it.toPath()))
        File(requireNotNull(it.parentFile).canonicalFile, it.name)
    }
    init {
        require(root.isAbsolute && platform in listOf("android-dex", "windows-managed"))
        checkNoLinks(this.root)
        ensureDirectory(this.root)
        listOf("staging", "inventories", "selected", "data", "ownership", "decisions").forEach { ensureDirectory(File(this.root, it)) }
    }
    fun prepare(packageSnapshot: VerifiedPluginPackage, source: PluginSource): PreparedPluginPackage {
        require(packageSnapshot.declaration.platform == platform)
        val id = packageSnapshot.declaration.manifest.id
        return writer(id) {
            validateBinding(readSelectionCore(id), packageSnapshot, source)
            validateBinding(readOwnership(id), packageSnapshot, source)
            val destination = inventory(packageSnapshot)
            if (destination.exists()) readInventory(destination, packageSnapshot.sha256, source)
            else {
                val stage = ensureDirectory(File(root, "staging/${UUID.randomUUID()}"))
                packageSnapshot.writeTo(stage)
                VerifiedPluginPackage.writeFile(File(stage, "source.json"), encode(receipt(packageSnapshot, source)))
                readInventory(stage, packageSnapshot.sha256, source)
                ensureDirectory(destination.parentFile!!); checkNoLinks(stage); checkNoLinks(destination)
                // Same owned filesystem. An incomplete staging tree never becomes selected inventory.
                Files.move(stage.toPath(), destination.toPath(), java.nio.file.StandardCopyOption.ATOMIC_MOVE)
                readInventory(destination, packageSnapshot.sha256, source)
            }
        }
    }
    fun readSelection(id: PluginId): PluginSelection? = writer(id) { readSelectionCore(id) }
    fun selectionIds(): List<PluginId> {
        val directory = File(root, "selected"); checkNoLinks(directory)
        val ids = linkedSetOf<PluginId>()
        Files.newDirectoryStream(directory.toPath()).use { paths ->
            for (path in paths) {
                val name = path.fileName.toString().removeSuffix(".bak")
                if (!name.endsWith(".json") || name.endsWith(".operation.json")) continue
                checkNoLinks(path.toFile()); ids.add(PluginId.parse(name.removeSuffix(".json"))); require(ids.size <= 128)
            }
        }
        return ids.sortedBy { it.value }
    }
    private fun readSelectionCore(id: PluginId): PluginSelection? {
        validateId(id)
        val base = File(root, "selected/${id.value}.json"); checkAtomicPaths(base)
        val atomic = AtomicFile(base)
        if (!base.exists() && !File(base.path + ".bak").exists()) return null
        val bytes = atomic.openRead().use { input ->
            val output = ByteArrayOutputStream(); val buffer = ByteArray(1024)
            while (true) {
                val count = input.read(buffer); if (count < 0) break
                require(output.size() + count <= 4096); output.write(buffer, 0, count)
            }
            output.toByteArray()
        }
        return decode(bytes).also { require(it.id == id.value) { "Selection identity mismatch" } }
    }
    fun readSelectedPackage(id: PluginId): PreparedPluginPackage? {
        val selection = readSelection(id) ?: return null
        val prepared = readInventory(File(root, "inventories/${selection.id}/${selection.version}/${selection.packageSha256}"),
            selection.packageSha256, PluginSource.parse(selection.source))
        require(receipt(prepared.packageSnapshot, prepared.source) == selection) { "Selection differs from inventory" }
        return prepared
    }
    fun dataDirectory(id: PluginId): File { validateId(id); return ensureDirectory(File(root, "data/${id.value}")) }
    private data class Decision(val id: String, val hash: String, val fingerprint: String, val enabled: Boolean)
    fun recordDecision(candidate: PreparedPluginPackage, review: PackageRiskReview, approval: PackageRiskApproval) = writer(candidate.packageSnapshot.declaration.manifest.id) {
        require(candidate.inventoryDirectory.absoluteFile == inventory(candidate.packageSnapshot))
        review.requireBoundTo(candidate.packageSnapshot.sha256); approval.requireBoundTo(review)
        writeDecision(Decision(candidate.packageSnapshot.declaration.manifest.id.value, candidate.packageSnapshot.sha256, approval.fingerprint, true))
    }
    fun hasCurrentApproval(id: PluginId, review: PackageRiskReview): Boolean = writer(id) {
        val decision = readDecision(id)
        review.status != PackageRiskStatus.Rejected && decision?.hash == review.packageSha256 &&
            decision.fingerprint == PackageRiskApproval.acknowledge(review).fingerprint
    }
    fun desiredEnabled(id: PluginId): Boolean = writer(id) {
        val selection = readSelectionCore(id); val decision = readDecision(id)
        selection != null && selection.packageSha256 == decision?.hash && decision.enabled
    }
    fun setDesiredEnabled(id: PluginId, expectedHash: String, enabled: Boolean) = writer(id) {
        val decision = readDecision(id)
        require(readSelectionCore(id)?.packageSha256 == expectedHash && decision?.hash == expectedHash)
        writeDecision(requireNotNull(decision).copy(enabled = enabled))
    }
    private fun readDecision(id: PluginId): Decision? {
        val file = File(root, "decisions/${id.value}.json"); checkAtomicPaths(file)
        if (!file.exists() && !File(file.path + ".bak").exists()) return null
        val text = AtomicFile(file).openRead().use { input ->
            val output = ByteArrayOutputStream(); val buffer = ByteArray(1024)
            while (true) { val count = input.read(buffer); if (count < 0) break; require(output.size() + count <= 4096); output.write(buffer, 0, count) }
            output.toByteArray().toString(Charsets.UTF_8)
        }
        var schema = 0; var enabled = false; val values = mutableMapOf<String, String>(); val seen = mutableSetOf<String>()
        JsonReader(StringReader(text)).use { reader ->
            reader.isLenient = false; reader.beginObject()
            while (reader.hasNext()) {
                val name = reader.nextName(); require(seen.add(name))
                when (name) {
                    "schemaVersion" -> { require(reader.peek() == JsonToken.NUMBER); schema = reader.nextInt() }
                    "enabled" -> { require(reader.peek() == JsonToken.BOOLEAN); enabled = reader.nextBoolean() }
                    "id", "packageSha256", "reviewFingerprint" -> { require(reader.peek() == JsonToken.STRING); values[name] = reader.nextString() }
                    else -> error("Unknown decision field")
                }
            }
            reader.endObject(); require(reader.peek() == JsonToken.END_DOCUMENT && seen.size == 5 && schema == 1)
        }
        require(values["id"] == id.value && Regex("[a-f0-9]{64}").matches(values.getValue("packageSha256")) &&
            Regex("[a-f0-9]{64}").matches(values.getValue("reviewFingerprint")))
        return Decision(id.value, values.getValue("packageSha256"), values.getValue("reviewFingerprint"), enabled)
    }
    private fun writeDecision(decision: Decision) {
        val file = File(root, "decisions/${decision.id}.json"); checkAtomicPaths(file)
        val bytes = JSONObject().put("schemaVersion", 1).put("id", decision.id).put("packageSha256", decision.hash)
            .put("reviewFingerprint", decision.fingerprint).put("enabled", decision.enabled).toString().toByteArray()
        val atomic = AtomicFile(file); val output = atomic.startWrite()
        try { output.write(bytes); atomic.finishWrite(output) } catch (error: Throwable) { atomic.failWrite(output); throw error }
    }
    fun reserveOwnership(candidate: PreparedPluginPackage) = writer(candidate.packageSnapshot.declaration.manifest.id) {
        require(candidate.inventoryDirectory.absoluteFile == inventory(candidate.packageSnapshot)) { "Foreign inventory cannot reserve a data owner" }
        reserveOwnershipCore(candidate)
    }
    private fun readOwnership(id: PluginId): PluginSelection? {
        val file = File(root, "ownership/${id.value}.json"); checkNoLinks(file)
        if (!file.exists()) return null
        require(file.length() <= 4096)
        return decode(file.readBytes()).also { require(it.id == id.value) }
    }
    private fun reserveOwnershipCore(candidate: PreparedPluginPackage) {
        val id = candidate.packageSnapshot.declaration.manifest.id
        val existing = readOwnership(id); validateBinding(existing, candidate.packageSnapshot, candidate.source)
        if (existing == null) VerifiedPluginPackage.writeFile(File(root, "ownership/${id.value}.json"), encode(receipt(candidate.packageSnapshot, candidate.source)))
    }

    fun beginOperation(id: PluginId): AutoCloseable {
        validateId(id); val path = File(root, "selected/${id.value}.operation.lock"); checkNoLinks(path)
        val channel = FileChannel.open(path.toPath(), StandardOpenOption.CREATE, StandardOpenOption.WRITE)
        try {
            val lock = channel.tryLock() ?: error("Another operation owns this plugin")
            return AutoCloseable { try { lock.release() } finally { channel.close() } }
        } catch (error: Throwable) { channel.close(); throw error }
    }
    fun readOperation(id: PluginId): PluginInstallOperation? = writer(id) {
        val base = File(root, "selected/${id.value}.operation.json"); checkAtomicPaths(base)
        if (!base.exists() && !File(base.path + ".bak").exists()) null
        else {
            val bytes = AtomicFile(base).openRead().use { input ->
                val output = ByteArrayOutputStream(); val buffer = ByteArray(1024)
                while (true) { val count = input.read(buffer); if (count < 0) break; require(output.size() + count <= 4096); output.write(buffer, 0, count) }
                output.toByteArray()
            }
            val values = mutableMapOf<String, String?>()
            JsonReader(StringReader(bytes.toString(Charsets.UTF_8))).use { reader ->
                reader.isLenient = false; reader.beginObject()
                while (reader.hasNext()) {
                    val name = reader.nextName()
                    require(name in listOf("schemaVersion", "id", "previousHash", "candidateHash", "stage") && !values.containsKey(name))
                    values[name] = when {
                        name == "schemaVersion" -> { require(reader.peek() == JsonToken.NUMBER); reader.nextInt().toString() }
                        name == "previousHash" && reader.peek() == JsonToken.NULL -> { reader.nextNull(); null }
                        else -> { require(reader.peek() == JsonToken.STRING); reader.nextString() }
                    }
                }
                reader.endObject(); require(reader.peek() == JsonToken.END_DOCUMENT && values.size == 5)
            }
            val operation = PluginInstallOperation(values.getValue("schemaVersion")!!.toInt(), values.getValue("id")!!,
                values.getValue("previousHash"), values.getValue("candidateHash")!!, PluginInstallStage.valueOf(values.getValue("stage")!!))
            validateOperation(operation); require(operation.id == id.value)
            val selected = readSelectionCore(id)
            when {
                operation.stage == PluginInstallStage.Committed && selected?.packageSha256 != operation.candidateHash -> error("Committed operation differs from selected inventory; recovery required")
                operation.stage == PluginInstallStage.ReadyToCommit && selected?.packageSha256 == operation.candidateHash -> operation.copy(stage = PluginInstallStage.Committed)
                operation.stage == PluginInstallStage.ReadyToRemove && selected == null -> operation.copy(stage = PluginInstallStage.Uninstalled)
                operation.stage == PluginInstallStage.PendingRestart && selected?.packageSha256 != operation.candidateHash -> operation.copy(stage = PluginInstallStage.Prepared)
                else -> operation
            }
        }
    }
    fun writeOperation(operation: PluginInstallOperation) = writer(PluginId.parse(operation.id)) {
        validateOperation(operation)
        val base = File(root, "selected/${operation.id}.operation.json"); checkAtomicPaths(base)
        val bytes = JSONObject().put("schemaVersion", operation.schemaVersion).put("id", operation.id)
            .put("previousHash", operation.previousHash ?: JSONObject.NULL).put("candidateHash", operation.candidateHash)
            .put("stage", operation.stage.name).toString().toByteArray()
        val atomic = AtomicFile(base); val output = atomic.startWrite()
        try { output.write(bytes); atomic.finishWrite(output) } catch (error: Throwable) { atomic.failWrite(output); throw error }
    }
    fun removeSelection(id: PluginId, expectedHash: String) = writer(id) {
        check(readSelectionCore(id)?.packageSha256 == expectedHash)
        val base = File(root, "selected/${id.value}.json"); checkAtomicPaths(base)
        AtomicFile(base).delete() // Only this verified pointer/its system backup, never payload or user data.
    }
    private fun validateOperation(operation: PluginInstallOperation) {
        require(operation.schemaVersion == 1 && PluginId.tryParse(operation.id) != null && Regex("[a-f0-9]{64}").matches(operation.candidateHash) &&
            (operation.previousHash == null || Regex("[a-f0-9]{64}").matches(operation.previousHash)))
    }

    /** Last-write step after actual admission/lifecycle, optimistic compare prevents a stale operation selecting code. */
    fun commitSelection(candidate: PreparedPluginPackage, expectedPreviousHash: String?) = writer(candidate.packageSnapshot.declaration.manifest.id) {
        val packageSnapshot = candidate.packageSnapshot
        val id = packageSnapshot.declaration.manifest.id
        val current = readSelectionCore(id)
        check(current?.packageSha256 == expectedPreviousHash) { "Selection changed since operation began" }
        validateBinding(current, packageSnapshot, candidate.source)
        val expected = inventory(packageSnapshot)
        require(candidate.inventoryDirectory.absoluteFile == expected) { "Candidate belongs to another store" }
        val verified = readInventory(expected, packageSnapshot.sha256, candidate.source)
        require(receipt(verified.packageSnapshot, verified.source) == receipt(packageSnapshot, candidate.source))
        reserveOwnershipCore(candidate)
        val base = File(root, "selected/${id.value}.json"); checkAtomicPaths(base)
        val atomic = AtomicFile(base)
        val output = atomic.startWrite()
        try { output.write(encode(receipt(packageSnapshot, candidate.source))); atomic.finishWrite(output) }
        catch (error: Throwable) { atomic.failWrite(output); throw error }
    }
    private fun readInventory(directory: File, hash: String, source: PluginSource): PreparedPluginPackage {
        checkNoLinks(directory)
        val record = File(directory, "source.json"); checkNoLinks(record); require(record.length() <= 4096)
        val receipt = decode(record.readBytes())
        val archive = File(directory, "package.zip"); checkNoLinks(archive); require(archive.length() in 1..67108864)
        val packageSnapshot = VerifiedPluginPackage.read(archive.readBytes(), hash, platform)
        require(receipt == receipt(packageSnapshot, source)) { "Stored source binding mismatch" }
        val payload = File(directory, "payload")
        val actual = mutableListOf<File>(); val pending = ArrayDeque<File>(); pending.add(payload); var count = 0
        while (pending.isNotEmpty()) {
            val next = pending.removeLast(); checkNoLinks(next)
            val children = next.listFiles() ?: throw IllegalArgumentException("Missing payload directory")
            for (child in children) {
                require(++count <= 256); checkNoLinks(child)
                if (child.isDirectory) pending.add(child) else actual.add(child)
            }
        }
        require(actual.size == packageSnapshot.declaration.files.size) { "Payload file set changed" }
        for (claim in packageSnapshot.declaration.files) {
            val file = File(payload, claim.path); checkNoLinks(file)
            require(file.length() == claim.size)
            val digest = MessageDigest.getInstance("SHA-256")
            file.inputStream().use { input ->
                val buffer = ByteArray(8192)
                while (true) { val size = input.read(buffer); if (size < 0) break; digest.update(buffer, 0, size) }
            }
            require(digest.digest().joinToString("") { "%02x".format(it) }.equals(claim.sha256, true)) { "Stored payload changed" }
        }
        return PreparedPluginPackage(packageSnapshot, source, directory)
    }
    private fun inventory(packageSnapshot: VerifiedPluginPackage) = File(root,
        "inventories/${packageSnapshot.declaration.manifest.id.value}/${packageSnapshot.declaration.manifest.version}/${packageSnapshot.sha256}")
    private fun <T> writer(id: PluginId, body: () -> T): T {
        validateId(id); val file = File(root, "selected/${id.value}.lock"); checkNoLinks(file)
        return FileChannel.open(file.toPath(), StandardOpenOption.CREATE, StandardOpenOption.WRITE).use { channel ->
            val lock = channel.tryLock() ?: throw IllegalStateException("Another writer owns this plugin")
            try { body() } finally { lock.release() }
        }
    }
    private fun validateBinding(prior: PluginSelection?, packageSnapshot: VerifiedPluginPackage, source: PluginSource) {
        if (prior == null) return
        InstalledPluginBinding(PluginId.parse(prior.id), prior.publisher, PluginSource.parse(prior.source)).validateReplacement(packageSnapshot.declaration, source)
        require(prior.version != packageSnapshot.declaration.manifest.version || prior.packageSha256 == packageSnapshot.sha256) {
            "Published version cannot silently change bytes"
        }
    }
    private fun receipt(packageSnapshot: VerifiedPluginPackage, source: PluginSource) = PluginSelection(1,
        packageSnapshot.declaration.manifest.id.value, packageSnapshot.declaration.manifest.version,
        packageSnapshot.declaration.manifest.publisher, source.identity, packageSnapshot.sha256)
    private fun encode(value: PluginSelection) = JSONObject().put("schemaVersion", value.schemaVersion).put("id", value.id)
        .put("version", value.version).put("publisher", value.publisher).put("source", value.source).put("packageSha256", value.packageSha256)
        .toString().toByteArray()
    private fun decode(bytes: ByteArray): PluginSelection {
        try {
            require(bytes.size <= 4096)
            val values = mutableMapOf<String, String>()
            var schema = 0
            JsonReader(StringReader(bytes.toString(Charsets.UTF_8))).use { reader ->
                reader.isLenient = false; reader.beginObject()
                val seen = mutableSetOf<String>()
                while (reader.hasNext()) {
                    val name = reader.nextName(); require(seen.add(name)) { "Duplicate receipt field" }
                    if (name == "schemaVersion") { require(reader.peek() == JsonToken.NUMBER); schema = reader.nextInt() }
                    else {
                        require(name in listOf("id", "version", "publisher", "source", "packageSha256") && reader.peek() == JsonToken.STRING)
                        values[name] = reader.nextString()
                    }
                }
                reader.endObject(); require(reader.peek() == JsonToken.END_DOCUMENT && seen.size == 6 && schema == 1)
            }
            val result = PluginSelection(schema, values.getValue("id"), values.getValue("version"), values.getValue("publisher"),
                values.getValue("source"), values.getValue("packageSha256"))
            PluginId.parse(result.id); PluginId.parse(result.publisher); PluginSource.parse(result.source)
            require(result.version.length in 1..128 && PluginPackageDeclaration.canonicalVersion(result.version) && Regex("[a-f0-9]{64}").matches(result.packageSha256))
            return result
        } catch (error: Exception) { throw IllegalArgumentException("Corrupt receipt", error) }
    }
    private fun validateId(id: PluginId) { require(PluginId.tryParse(id.value) != null) }
    private fun ensureDirectory(file: File): File {
        checkNoLinks(file); require(file.isDirectory || file.mkdirs()); checkNoLinks(file); return file
    }
    private fun checkNoLinks(file: File) {
        var cursor: File? = file.absoluteFile
        while (cursor != null) { require(!Files.isSymbolicLink(cursor.toPath())) { "Linked storage path" }; cursor = cursor.parentFile }
    }
    private fun checkAtomicPaths(base: File) {
        checkNoLinks(base); checkNoLinks(File(base.path + ".bak")); checkNoLinks(File(base.path + ".new"))
    }
}
