package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.IPluginDataStore
import com.modi.connect.core.plugins.PluginDataLimits
import kotlinx.coroutines.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.File
import java.io.IOException
import java.nio.file.Files
import java.nio.file.Path
import java.nio.file.StandardCopyOption
import java.util.UUID

/** Native owner path only. Provider retains a single store/gate per plugin. No Android Context needed.
 * Scoped SDK protects cooperative calls, not malicious same-UID filesystem access. */
class FilePluginDataStore(ownedDirectory: File) : IPluginDataStore {
    private val root = ownedDirectory.absoluteFile.toPath().normalize()
    private val gate = Mutex()
    private var prepared = false
    init { require(ownedDirectory.isAbsolute) }
    override suspend fun read(key: String): ByteArray? {
        val name = normalizeKey(key)
        return operation {
            val file = root.resolve(name); checkUnlinked(file)
            if (!Files.exists(file)) null
            else file.toFile().inputStream().use { input ->
                val size = Files.size(file); if (size > PluginDataLimits.maximumValueBytes) throw IOException("Stored value exceeds budget")
                val bytes = ByteArray(size.toInt()); var read = 0
                while (read < bytes.size) { val count = input.read(bytes, read, bytes.size - read); if (count < 0) throw IOException("Stored value changed"); read += count }
                if (input.read() != -1) throw IOException("Stored value grew while reading")
                currentCoroutineContext().ensureActive(); bytes
            }
        }
    }
    override suspend fun write(key: String, value: ByteArray) {
        val name = normalizeKey(key); require(value.size <= PluginDataLimits.maximumValueBytes)
        val captured = value.copyOf()
        operation {
            val target = root.resolve(name); checkUnlinked(target)
            var total = captured.size.toLong(); var count = 1
            Files.newDirectoryStream(root).use { entries ->
                for (entry in entries) {
                    checkUnlinked(entry); if (Files.isDirectory(entry)) throw IOException("Unexpected data subdirectory")
                    if (entry.fileName.toString() == name) continue
                    count++; total += Files.size(entry)
                    if (count > PluginDataLimits.maximumKeys || total > PluginDataLimits.maximumStoredBytes) throw IOException("Plugin data quota exceeded")
                }
            }
            val temporary = root.resolve(".pending-" + UUID.randomUUID().toString().replace("-", ""))
            try {
                Files.createFile(temporary)
                temporary.toFile().outputStream().use { output -> output.write(captured); output.fd.sync() }
                currentCoroutineContext().ensureActive(); checkUnlinked(target)
                Files.move(temporary, target, StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
            } finally { Files.deleteIfExists(temporary) }
        }
    }
    override suspend fun delete(key: String) {
        val name = normalizeKey(key)
        operation { val target = root.resolve(name); checkUnlinked(target); currentCoroutineContext().ensureActive(); Files.deleteIfExists(target) }
    }
    private suspend fun <T> operation(action: suspend () -> T): T = withContext(Dispatchers.IO) {
        gate.withLock {
            currentCoroutineContext().ensureActive(); checkUnlinked(root); Files.createDirectories(root); checkUnlinked(root)
            if (!prepared) {
                var count = 0
                Files.newDirectoryStream(root, ".pending-*").use { entries ->
                    for (entry in entries) {
                        checkUnlinked(entry)
                        if (++count > 128 || !Regex("[.]pending-[0-9a-f]{32}").matches(entry.fileName.toString())) throw IOException("Unexpected staging entry")
                        Files.delete(entry)
                    }
                }
                prepared = true
            }
            action()
        }
    }
    private fun normalizeKey(key: String): String {
        require(Regex("[A-Za-z0-9][A-Za-z0-9._-]{0,63}").matches(key) && !key.endsWith('.') &&
            !Regex("CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9]", RegexOption.IGNORE_CASE).matches(key.substringBefore('.'))) { "Expected a portable flat plugin data key" }
        return key.lowercase(java.util.Locale.ROOT)
    }
    private fun checkUnlinked(path: Path) {
        var current: Path? = path
        while (current != null) {
            if (Files.isSymbolicLink(current)) throw IOException("Linked plugin data path")
            current = current.parent
        }
    }
}
