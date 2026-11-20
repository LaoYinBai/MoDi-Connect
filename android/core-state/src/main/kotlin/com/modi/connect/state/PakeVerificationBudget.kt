package com.modi.connect.state

import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.file.Files
import java.util.UUID

/** Verifier attempt reservations. Only the local enrollment owner can open a new fixed window. */
internal object PakeVerificationBudget {
    private const val MaximumRegistrations = 128
    private const val MaximumAttempts = 5
    private const val MaximumWindowSeconds = 900
    private const val HeaderBytes = 39
    private const val AttemptBytes = 16
    private val magic = "MPRG".encodeToByteArray()

    private data class Window(val id: String, val observedAt: Long, val expiresAt: Long, val allowance: Int,
        val attempts: List<String>)

    fun begin(directory: File, registration: String, now: Long, expires: Long, allowance: Int): String {
        require(isId(registration) && now > 0 && expires > now && expires - now <= MaximumWindowSeconds &&
            allowance in 1..MaximumAttempts) { "Invalid PAKE verification window" }
        val path = File(directory, "pake-$registration.bin")
        val prior = read(path)
        check(prior == null || now >= prior.observedAt && now >= prior.expiresAt) {
            "The previous PAKE verification window is still fixed"
        }
        if (prior == null) Files.newDirectoryStream(directory.toPath(), "pake-*.bin").use { entries ->
            check(entries.asSequence().take(MaximumRegistrations).count() < MaximumRegistrations) {
                "PAKE registration budget exhausted"
            }
        }
        val next = Window(UUID.randomUUID().toString().replace("-", ""), now, expires, allowance, emptyList())
        write(path, next)
        return next.id
    }

    fun tryReserve(directory: File, registration: String, window: String, attempt: String, now: Long): Boolean {
        if (!isId(registration) || !isId(window) || !isId(attempt) || now <= 0) return false
        val path = File(directory, "pake-$registration.bin")
        val current = read(path) ?: return false
        if (current.id != window || now < current.observedAt) return false
        if (now >= current.expiresAt) {
            if (current.observedAt < current.expiresAt) write(path, current.copy(observedAt = now))
            return false
        }
        if (current.attempts.size == current.allowance || attempt in current.attempts) return false
        write(path, current.copy(observedAt = now, attempts = current.attempts + attempt))
        return true
    }

    private fun isId(value: String) =
        value.length == 32 && value.all { it in '0'..'9' || it in 'a'..'f' } && value.any { it != '0' }

    private fun read(path: File): Window? {
        NextCoreStateStore.checkNoLinks(path)
        if (!path.exists()) return null
        val buffer = path.inputStream().use { stream ->
            val channel = stream.channel
            val size = channel.size()
            if (size !in HeaderBytes.toLong()..(HeaderBytes + MaximumAttempts * AttemptBytes).toLong())
                throw IOException("Invalid PAKE verification ledger size")
            ByteBuffer.allocate(size.toInt()).order(ByteOrder.LITTLE_ENDIAN).apply {
                while (hasRemaining()) if (channel.read(this) < 0) throw IOException("Truncated PAKE verification ledger")
                flip()
            }
        }
        if (!ByteArray(4).also { buffer.get(it) }.contentEquals(magic) || buffer.get() != 1.toByte())
            throw IOException("Invalid PAKE verification ledger")
        fun hex() = ByteArray(16).also { buffer.get(it) }.joinToString("") {
            it.toUByte().toString(16).padStart(2, '0')
        }
        val id = hex()
        val observed = buffer.long
        val expires = buffer.long
        val allowance = buffer.get().toUByte().toInt()
        val count = buffer.get().toUByte().toInt()
        if (!isId(id) || observed <= 0 || expires <= 0 || expires - observed > MaximumWindowSeconds ||
            allowance !in 1..MaximumAttempts || count > allowance || buffer.remaining() != count * AttemptBytes)
            throw IOException("Invalid PAKE verification budget")
        val attempts = List(count) { hex() }
        if (attempts.any { !isId(it) } || attempts.distinct().size != count) throw IOException("Invalid PAKE attempt evidence")
        return Window(id, observed, expires, allowance, attempts)
    }

    private fun write(path: File, window: Window) {
        fun bytes(value: String) = ByteArray(16) { index -> value.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
        val output = ByteBuffer.allocate(HeaderBytes + window.attempts.size * AttemptBytes).order(ByteOrder.LITTLE_ENDIAN)
        output.put(magic).put(1).put(bytes(window.id)).putLong(window.observedAt).putLong(window.expiresAt)
            .put(window.allowance.toByte()).put(window.attempts.size.toByte())
        window.attempts.forEach { output.put(bytes(it)) }
        val temporary = File(path.path + ".new")
        NextCoreStateStore.checkNoLinks(temporary)
        if (temporary.exists() && !temporary.delete()) throw IOException("Cannot discard uncommitted PAKE verification budget")
        NextCoreStateStore.writeOwnedDocument(path, output.array())
    }
}
