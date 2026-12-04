package com.modi.connect.pluginhosting

import android.content.Context
import com.modi.connect.core.plugins.IPlugin
import com.modi.connect.core.plugins.PluginId
import dalvik.system.DexClassLoader
import dalvik.system.DexFile
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.ByteArrayInputStream
import java.io.File
import java.nio.ByteBuffer
import java.nio.file.Files
import java.nio.file.StandardOpenOption
import java.security.MessageDigest
import java.util.zip.ZipInputStream

/** Platform loading adapter. Same-UID DEX is NOT malicious-code isolation. */
object DexPluginLoader {
    private const val MAX_ARTIFACT_BYTES = 32 * 1024 * 1024
    private const val MAX_EXPANDED_BYTES = 64 * 1024 * 1024
    private val sdkPackages = listOf("com.modi.connect.core.plugins.", "com.modi.connect.core.channels.",
        "com.modi.connect.core.transports.", "com.modi.connect.core.connectivity.", "com.modi.connect.core.peers.",
        "com.modi.connect.core.sessions.", "com.modi.connect.core.protocols.", "com.modi.connect.core.trust.")

    /** Integrity is relative to host-supplied claims. Source/risk/activation admission is separate. */
    fun load(context: Context, id: PluginId, version: String, artifact: ByteArray, sha256: String, entryType: String): LoadedDexPlugin {
        val file = inspect(context, id, version, artifact, sha256, entryType)
        val parent = requireNotNull(IPlugin::class.java.classLoader)
        val loader = DexClassLoader(file.absolutePath, context.codeCacheDir.absolutePath, null, parent)
        val type = loader.loadClass(entryType)
        require(type.classLoader === loader && IPlugin::class.java.isAssignableFrom(type)) { "Entry does not implement host SDK" }
        val plugin = type.getDeclaredConstructor().newInstance() as IPlugin
        return LoadedDexPlugin(plugin, loader, file)
    }

    /** Reads bounded DEX metadata only. No ClassLoader/entry construction; shared by admission and loading. */
    @Suppress("DEPRECATION")
    fun inspect(context: Context, id: PluginId, version: String, artifact: ByteArray, sha256: String, entryType: String): File {
        require(version.length <= 128 && PluginPackageDeclaration.canonicalVersion(version)) { "Invalid inventory version component" }
        require(PluginId.tryParse(id.value) != null) { "Invalid code owner" }
        require(artifact.size in 1..MAX_ARTIFACT_BYTES) { "Artifact budget exceeded" }
        require(sha256.length == 64 && sha256.all { it in "0123456789abcdefABCDEF" }) { "Invalid hash" }
        // Capture caller-owned bytes once. File/class loading never rereads mutable source input.
        val bytes = artifact.copyOf()
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        require(MessageDigest.isEqual(digest, decodeHex(sha256))) { "Hash mismatch" }
        inspectArchive(bytes)

        var directory = context.filesDir.canonicalFile
        for (part in listOf("plugin-inventory", id.value, version)) {
            val next = File(directory, part)
            require(next.canonicalPath == next.absolutePath) { "Linked inventory directory" }
            require(next.isDirectory || next.mkdir()) { "Cannot create owned inventory directory" }
            directory = next
        }
        val file = File(directory, sha256.lowercase() + ".jar")
        if (!file.exists()) {
            // Android 14+: mark read-only after opening, before writing; never truncate an existing candidate.
            Files.newByteChannel(file.toPath(), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE).use { channel ->
                check(file.setReadOnly()) { "Cannot apply read-only code policy" }
                val buffer = ByteBuffer.wrap(bytes)
                while (buffer.hasRemaining()) channel.write(buffer)
            }
        }
        require(file.canonicalPath == file.absolutePath && !file.canWrite() && file.length() == bytes.size.toLong()) {
            "Inventory changed or is writable"
        }
        require(MessageDigest.isEqual(MessageDigest.getInstance("SHA-256").digest(file.readBytes()), digest)) { "Inventory hash mismatch" }
        val dex = DexFile(file.absolutePath)
        try {
            val names = dex.entries(); var count = 0; var entryFound = false
            while (names.hasMoreElements()) {
                require(++count <= 65536) { "DEX type budget exceeded" }
                val name = names.nextElement()
                require(sdkPackages.none(name::startsWith)) { "Duplicate host SDK in DEX" }
                if (name == entryType) entryFound = true
            }
            require(entryFound) { "Missing declared entry type" }
        } finally { dex.close() }
        return file
    }

    private fun decodeHex(value: String) = ByteArray(32) { value.substring(it * 2, it * 2 + 2).toInt(16).toByte() }

    private fun inspectArchive(bytes: ByteArray) {
        var count = 0
        var expanded = 0L
        val names = mutableSetOf<String>()
        ZipInputStream(ByteArrayInputStream(bytes)).use { zip ->
            while (true) {
                val entry = zip.nextEntry ?: break
                require(++count <= 16 && names.add(entry.name) &&
                    Regex("classes(?:(?:[2-9]|[1-9][0-9]+))?\\.dex").matches(entry.name)) { "Only bounded DEX entries are allowed in a managed artifact" }
                val buffer = ByteArray(8192)
                while (true) {
                    val read = zip.read(buffer)
                    if (read < 0) break
                    expanded += read
                    require(expanded <= MAX_EXPANDED_BYTES) { "Expanded artifact budget exceeded" }
                }
                zip.closeEntry()
            }
        }
        require(count > 0) { "No DEX image" }
    }
}

/** Logical release only. ART class/code collection is cooperative and is not promised. */
class LoadedDexPlugin internal constructor(plugin: IPlugin, loader: ClassLoader, val inventoryFile: File) {
    @Volatile private var instance: IPlugin? = plugin
    private var codeLoader: ClassLoader? = loader
    private val releaseGate = Mutex()
    private var releaseFailure: Throwable? = null
    private var implementationReleased = false
    val plugin: IPlugin get() = checkNotNull(instance) { "Plugin has been logically unloaded" }

    /** Host first releases implementation, then joins owned resources, then permits logical code release. */
    suspend fun releaseImplementation() = releaseGate.withLock { releaseImplementationCore() }

    suspend fun release() = releaseGate.withLock {
        if (instance == null) return@withLock
        releaseImplementationCore()
        instance = null
        codeLoader = null
    }

    private suspend fun releaseImplementationCore() {
        if (implementationReleased || instance == null) return
        releaseFailure?.let { throw it }
        try { plugin.release() }
        catch (error: Throwable) { releaseFailure = error; throw error }
        implementationReleased = true
    }
}
