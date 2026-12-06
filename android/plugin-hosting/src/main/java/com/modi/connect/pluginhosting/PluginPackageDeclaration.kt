package com.modi.connect.pluginhosting

import android.util.JsonReader
import android.util.JsonToken
import com.modi.connect.core.plugins.*
import java.io.StringReader
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.util.Collections

data class PackageFileClaim(val path: String, val size: Long, val sha256: String)

/** Static platform parser only: no class loading, network request or install/build script execution.
 * Parsing is not API compatibility resolution, source authentication or permission to execute. */
class PluginPackageDeclaration private constructor(val manifest: PluginManifest, val platform: String,
    val entryAssembly: String, val entryType: String, files: List<PackageFileClaim>) {
    val files: List<PackageFileClaim> = Collections.unmodifiableList(ArrayList(files))
    companion object {
        internal fun parseStrictObject(utf8: ByteArray, maximumBytes: Int): Map<String, Any?> {
            require(utf8.size in 1..maximumBytes)
            val text = Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(utf8)).toString()
            return JsonReader(StringReader(text)).use { reader ->
                reader.isLenient = false
                val value = read(reader, 0).objectValue()
                require(reader.peek() == JsonToken.END_DOCUMENT) { "Multiple JSON roots" }
                value
            }
        }
        fun parse(utf8: ByteArray): PluginPackageDeclaration {
            require(utf8.size in 1..262144) { "Manifest budget exceeded" }
            try {
                val root = parseStrictObject(utf8, 262144)
                root.fields("schemaVersion", "id", "publisher", "version", "apiRange", "platform", "entry", "roles", "deployment",
                    "providedCapabilities", "providedServices", "packageDependencies", "serviceDependencies", "remoteRequirements", "requestedPermissions", "files")
                val version = root.text("version", 128)
                require(canonicalVersion(version)) { "Package version must be canonical SemVer" }
                val platform = root.text("platform")
                require(platform == "windows-managed" || platform == "android-dex") { "Unsupported package platform" }
                val entry = root["entry"].objectValue()
                entry.fields("assembly", "type")
                val assembly = entry.text("assembly"); val type = entry.text("type")
                require(Regex("[A-Za-z_][A-Za-z0-9_.-]{0,127}").matches(assembly) && !assembly.contains("..") &&
                    Regex("[A-Za-z_][A-Za-z0-9_]*(?:[.+$][A-Za-z_][A-Za-z0-9_]*)*").matches(type)) { "Invalid static entry identity" }
                val schema = root.number("schemaVersion")
                require(schema in Int.MIN_VALUE..Int.MAX_VALUE)
                val manifest = PluginManifest(PluginId.parse(root.text("id")), root.text("publisher"), version, root.text("apiRange"),
                    schemaVersion = schema.toInt(),
                    roles = root.items("roles", true).map { when (it) {
                        "business" -> PluginRole.Business; "transport" -> PluginRole.Transport
                        "core-service" -> PluginRole.CoreService; "ui" -> PluginRole.Ui
                        "data-pipeline" -> PluginRole.DataPipeline; "policy" -> PluginRole.Policy
                        "external-bridge" -> PluginRole.ExternalBridge
                        else -> throw IllegalArgumentException("Unknown plugin role")
                    } },
                    deployment = when (root.text("deployment")) {
                        "single-end" -> PluginDeployment.SingleEnd; "coordinated" -> PluginDeployment.Coordinated
                        else -> throw IllegalArgumentException("Unknown deployment")
                    },
                    providedCapabilities = root.items("providedCapabilities").map { CapabilityId.parse(it.stringValue()) },
                    providedServices = root.items("providedServices").map { value -> value.objectValue().let {
                        it.fields("capabilityId", "contractVersion"); ProvidedService(CapabilityId.parse(it.text("capabilityId")), it.text("contractVersion"))
                    } },
                    packageDependencies = root.items("packageDependencies").map { value -> value.objectValue().let {
                        it.fields("pluginId", "versionRange", "optional"); PackageDependency(PluginId.parse(it.text("pluginId")), it.text("versionRange"), it.optional())
                    } },
                    serviceDependencies = root.items("serviceDependencies").map { value -> value.objectValue().let {
                        it.fields("capabilityId", "contractRange", "optional"); ServiceDependency(CapabilityId.parse(it.text("capabilityId")), it.text("contractRange"), it.optional())
                    } },
                    remoteRequirements = root.items("remoteRequirements").map { value -> value.objectValue().let {
                        it.fields("capabilityId", "contractRange", "companionPlugin"); RemoteCapabilityRequirement(CapabilityId.parse(it.text("capabilityId")),
                            it.text("contractRange"), if (it.containsKey("companionPlugin")) PluginId.parse(it.text("companionPlugin")) else null)
                    } },
                    requestedPermissions = root.items("requestedPermissions").map { it.stringValue() })
                require(PluginManifestValidator.checkShape(manifest).isEmpty()) { "Invalid static manifest shape" }
                val seen = mutableSetOf<String>()
                var total = 0L
                val files = root.items("files", true).map { value -> value.objectValue().let {
                    it.fields("path", "size", "sha256")
                    val path = it.text("path", 240); val size = it.number("size"); val hash = it.text("sha256", 64)
                    require(portablePath(path, platform) && seen.add(path.lowercase(java.util.Locale.ROOT)) &&
                        size in 0..(32L * 1024 * 1024) && Regex("[a-fA-F0-9]{64}").matches(hash)) { "Invalid package inventory claim" }
                    total += size
                    PackageFileClaim(path, size, hash.lowercase(java.util.Locale.ROOT))
                } }
                require(files.isNotEmpty() && total <= 128L * 1024 * 1024) { "Package inventory budget exceeded" }
                return PluginPackageDeclaration(manifest, platform, assembly, type, files)
            } catch (error: IllegalArgumentException) { throw error }
            catch (error: Exception) { throw IllegalArgumentException("Malformed static plugin declaration", error) }
        }

        internal fun canonicalVersion(value: String): Boolean {
            if (!Regex("(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?").matches(value)) return false
            val withoutMetadata = value.substringBefore('+')
            val dash = withoutMetadata.indexOf('-')
            return dash < 0 || withoutMetadata.substring(dash + 1).split('.').all { part ->
                part.length == 1 || part.any { it !in '0'..'9' } || part[0] != '0'
            }
        }
        internal fun portablePath(path: String, platform: String): Boolean {
            if (path.length !in 1..240 || path.contains('\\') || path.contains(':') || path.startsWith('/')) return false
            val extension = path.substringAfterLast('.', "")
            if (extension !in if (platform == "windows-managed") listOf("dll", "json") else listOf("jar", "json")) return false
            return path.split('/').all { part -> part.isNotEmpty() && part !in listOf(".", "..") && part == part.trim() && !part.endsWith('.') &&
                part.none { it.isISOControl() || it in "<>\"|?*" } &&
                !Regex("(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])", RegexOption.IGNORE_CASE).matches(part.substringBefore('.')) }
        }
        private fun read(reader: JsonReader, depth: Int): Any? {
            require(depth <= 16) { "Manifest depth exceeded" }
            return when (reader.peek()) {
                JsonToken.BEGIN_OBJECT -> {
                    reader.beginObject()
                    val result = linkedMapOf<String, Any?>()
                    while (reader.hasNext()) {
                        val key = reader.nextName()
                        require(result.size < 128 && !result.containsKey(key)) { "Duplicate field or object budget exceeded" }
                        result[key] = read(reader, depth + 1)
                    }
                    reader.endObject(); result
                }
                JsonToken.BEGIN_ARRAY -> {
                    reader.beginArray(); val result = mutableListOf<Any?>()
                    while (reader.hasNext()) { require(result.size < 128); result.add(read(reader, depth + 1)) }
                    reader.endArray(); result
                }
                JsonToken.STRING -> reader.nextString()
                JsonToken.NUMBER -> NumberToken(reader.nextString())
                JsonToken.BOOLEAN -> reader.nextBoolean()
                JsonToken.NULL -> { reader.nextNull(); null }
                else -> throw IllegalArgumentException("Unexpected JSON token")
            }
        }
        @Suppress("UNCHECKED_CAST")
        private fun Any?.objectValue() = this as? Map<String, Any?> ?: throw IllegalArgumentException("Expected object")
        private fun Any?.stringValue() = this as? String ?: throw IllegalArgumentException("Expected string")
        private fun Map<String, Any?>.fields(vararg allowed: String) { require(keys.all { it in allowed }) { "Unknown declaration field" } }
        private fun Map<String, Any?>.text(key: String, maximum: Int = 256): String = get(key).stringValue().also {
            require(it.isNotEmpty() && it.length <= maximum && it == it.trim() && it.none(Char::isISOControl)) { "Invalid declaration text" }
        }
        private fun Map<String, Any?>.number(key: String): Long {
            val raw = (get(key) as? NumberToken)?.value ?: throw IllegalArgumentException("Expected integer")
            require(Regex("-?(?:0|[1-9][0-9]*)").matches(raw)) { "Noncanonical integer" }
            return raw.toLong()
        }
        private fun Map<String, Any?>.items(key: String, required: Boolean = false): List<*> {
            if (!containsKey(key) && !required) return emptyList<Any?>()
            return get(key) as? List<*> ?: throw IllegalArgumentException("Expected array")
        }
        private fun Map<String, Any?>.optional(): Boolean = if (containsKey("optional")) get("optional") as? Boolean
            ?: throw IllegalArgumentException("Expected boolean") else false
        private data class NumberToken(val value: String)
    }
}
