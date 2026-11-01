package com.modi.connect.pluginhosting

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.nio.file.StandardOpenOption
import java.security.MessageDigest
import java.util.zip.ZipInputStream

/** Exact-byte archive snapshot, not a source/authenticity or code-safety assertion. Android heap budget is explicit. */
class VerifiedPluginPackage private constructor(private val archive: ByteArray, val sha256: String,
    val declaration: PluginPackageDeclaration, private val files: Map<String, ByteArray>) {
    val archiveSize: Int get() = archive.size
    companion object {
        fun read(archive: ByteArray, expectedSha256: String, expectedPlatform: String): VerifiedPluginPackage {
            require(archive.size in 1..67108864 && Regex("[a-fA-F0-9]{64}").matches(expectedSha256)) { "Invalid archive budget/hash" }
            val snapshot = archive.copyOf()
            val hash = digest(snapshot)
            require(hash.equals(expectedSha256, true)) { "Package hash mismatch" }
            val entries = linkedMapOf<String, ByteArray>()
            val names = mutableSetOf<String>()
            var total = 0L
            ZipInputStream(ByteArrayInputStream(snapshot)).use { zip ->
                while (true) {
                    val entry = zip.nextEntry ?: break
                    require(entries.size < 129 && !entry.isDirectory && names.add(entry.name.lowercase(java.util.Locale.ROOT))) { "Duplicate/directory archive entry" }
                    require(entry.name == "plugin.json" || PluginPackageDeclaration.portablePath(entry.name, expectedPlatform)) { "Invalid archive path" }
                    val maximum = if (entry.name == "plugin.json") 262144 else 33554432
                    val output = ByteArrayOutputStream()
                    val buffer = ByteArray(8192)
                    while (true) {
                        val count = zip.read(buffer); if (count < 0) break
                        require(output.size().toLong() + count <= maximum && total + count <= 67108864) { "Expanded archive budget exceeded" }
                        output.write(buffer, 0, count); total += count
                    }
                    entries[entry.name] = output.toByteArray(); zip.closeEntry()
                }
            }
            val manifest = PluginPackageDeclaration.parse(entries.remove("plugin.json") ?: error("Missing plugin.json"))
            require(manifest.platform == expectedPlatform && entries.size == manifest.files.size) { "Platform or exact inventory mismatch" }
            for (claim in manifest.files) {
                val bytes = entries[claim.path] ?: throw IllegalArgumentException("Missing exact file")
                require(bytes.size.toLong() == claim.size && digest(bytes).equals(claim.sha256, true)) { "Payload size/hash mismatch" }
            }
            return VerifiedPluginPackage(snapshot, hash, manifest, entries)
        }
        internal fun digest(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
        internal fun writeFile(file: File, bytes: ByteArray) {
            FileChannel.open(file.toPath(), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE).use { channel ->
                val buffer = ByteBuffer.wrap(bytes)
                while (buffer.hasRemaining()) channel.write(buffer)
                channel.force(true)
            }
        }
    }
    internal fun writeTo(directory: File) {
        writeFile(File(directory, "package.zip"), archive)
        val payload = File(directory, "payload"); check(payload.mkdir())
        for ((relative, bytes) in files) {
            val target = File(payload, relative)
            check(target.parentFile!!.isDirectory || target.parentFile!!.mkdirs())
            writeFile(target, bytes)
        }
    }
}
