package com.modi.connect.state

import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.nio.file.StandardOpenOption
import java.security.GeneralSecurityException
import java.security.SecureRandom

/** One host-owned software identity. Opening an older or damaged profile never initializes it. */
class ProtectedLocalIdentity(
    profileRoot: File,
    private val protect: (ByteArray) -> ByteArray,
    private val unprotect: (ByteArray) -> ByteArray,
    private val derivePublicKey: (ByteArray) -> ByteArray,
    private val signExact: (ByteArray, ByteArray) -> ByteArray,
    trustDomainRoot: Boolean = false,
) {
    private val isTrustDomainRoot = trustDomainRoot
    private val path = profileRoot.toPath().normalize().resolve(identityPath(trustDomainRoot)).toFile()

    init { require(profileRoot.isAbsolute) { "An absolute owned profile root is required" } }

    internal fun ownsProfile(root: File, trustDomainRoot: Boolean = false): Boolean = root.isAbsolute &&
        path.toPath() == root.toPath().normalize().resolve(identityPath(trustDomainRoot))

    private fun identityPath(trustDomainRoot: Boolean) = if (trustDomainRoot) "nextcore2/trust-root.bin" else "nextcore2/identity.bin"

    internal fun stageReplacementDomainRoot(): ByteArray {
        check(isTrustDomainRoot) { "Device local identity is never overwritten by domain reset" }
        val staging = File(path.path + ".domain-reset")
        listOf(path, staging).forEach { NextCoreStateStore.checkNoLinks(it) }
        if (staging.exists()) Files.delete(staging.toPath())
        Files.createDirectories(path.toPath().parent)
        val seed = ByteArray(KeySize).also { SecureRandom().nextBytes(it) }
        return try {
            val publicKey = derivePublicKey(seed)
            val protected = protect(seed)
            check(publicKey.size == KeySize && protected.size in 1..(MaxRecordSize - KeySize - header.size))
            writeNew(staging, header + publicKey + protected)
            publicKey
        } finally { seed.fill(0) }
    }

    internal fun commitReplacementDomainRoot() {
        check(isTrustDomainRoot) { "Device local identity is never overwritten by domain reset" }
        val staging = File(path.path + ".domain-reset")
        listOf(path, staging).forEach { NextCoreStateStore.checkNoLinks(it) }
        Files.move(staging.toPath(), path.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    }

    internal fun discardReplacementDomainRoot() {
        val staging = File(path.path + ".domain-reset")
        NextCoreStateStore.checkNoLinks(staging)
        if (staging.exists()) Files.delete(staging.toPath())
    }

    fun initialize(): ByteArray {
        val staging = File(path.path + ".new")
        val marker = File(path.path + ".created")
        listOf(path, staging, marker).forEach { NextCoreStateStore.checkNoLinks(it) }
        if (path.exists() || staging.exists()) throw IOException("Existing identity requires validation or recovery")
        Files.createDirectories(path.toPath().parent)
        // Reserving first prevents a failed initialization from becoming an implicit identity reset.
        writeNew(marker, header)
        val seed = ByteArray(KeySize).also { SecureRandom().nextBytes(it) }
        return try {
            val publicKey = derivePublicKey(seed)
            val protected = protect(seed)
            check(publicKey.size == KeySize && protected.size in 1..(MaxRecordSize - KeySize - header.size))
            writeNew(staging, header + publicKey + protected)
            if (path.exists()) throw IOException("Existing identity requires validation or recovery")
            Files.move(staging.toPath(), path.toPath(), StandardCopyOption.ATOMIC_MOVE)
            publicKey
        } finally { seed.fill(0) }
    }

    fun readPublicKey(): ByteArray = withVerifiedSeed { _, key -> key }

    /** The caller already validated the owner, purpose and deadline of its native signature request. */
    fun sign(expectedKey: ByteArray, message: ByteArray): ByteArray {
        require(expectedKey.size == KeySize && message.size in 1..4096)
        return withVerifiedSeed { seed, key ->
            check(expectedKey.contentEquals(key)) { "Selected identity changed" }
            signExact(seed, message).also { check(it.size == 64) { "Invalid identity signature" } }
        }
    }

    private fun <T> withVerifiedSeed(use: (ByteArray, ByteArray) -> T): T {
        NextCoreStateStore.checkNoLinks(path)
        val record = FileChannel.open(path.toPath(), StandardOpenOption.READ).use { input ->
            val size = input.size()
            if (size <= header.size + KeySize || size > MaxRecordSize) throw IOException("Invalid identity length")
            val buffer = ByteBuffer.allocate(size.toInt())
            while (buffer.hasRemaining()) if (input.read(buffer) < 0) throw IOException("Truncated identity")
            buffer.array()
        }
        if (!record.copyOfRange(0, header.size).contentEquals(header)) throw IOException("Unknown identity format")
        val key = record.copyOfRange(header.size, header.size + KeySize)
        val seed = unprotect(record.copyOfRange(header.size + KeySize, record.size))
        return try {
            if (seed.size != KeySize || !derivePublicKey(seed).contentEquals(key))
                throw GeneralSecurityException("Protected identity does not match its public key")
            use(seed, key)
        } finally { seed.fill(0) }
    }

    private fun writeNew(file: File, bytes: ByteArray) {
        FileChannel.open(file.toPath(), StandardOpenOption.CREATE_NEW, StandardOpenOption.WRITE).use { output ->
            val buffer = ByteBuffer.wrap(bytes)
            while (buffer.hasRemaining()) output.write(buffer)
            output.force(true)
        }
    }

    private companion object {
        val header = "MDI1".encodeToByteArray()
        const val KeySize = 32
        const val MaxRecordSize = 4096
    }
}
