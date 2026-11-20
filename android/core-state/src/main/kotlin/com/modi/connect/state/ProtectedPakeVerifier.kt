package com.modi.connect.state

import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.security.MessageDigest

/** The enrollment owner's platform-protected verifier record, bound to its profile and registration. */
internal object ProtectedPakeVerifier {
    private const val HeaderBytes = 5
    private const val RegistrationBytes = 16
    private const val DigestBytes = 32
    private const val VerifierBytes = 97
    private const val MaximumFileBytes = 4096
    private const val ParametersOffset = 4 + RegistrationBytes + DigestBytes
    private const val RecordOffset = ParametersOffset + DigestBytes
    private val plainMagic = "MPVR".encodeToByteArray()
    private val fileMagic = "MPVK".encodeToByteArray()

    fun store(path: File, registration: String, owner: String, parametersDigest: String, record: ByteArray,
        protect: (ByteArray) -> ByteArray) {
        require(record.size == VerifierBytes) { "Invalid PAKE verifier size" }
        val temporary = File(path.path + ".new")
        NextCoreStateStore.checkNoLinks(path)
        NextCoreStateStore.checkNoLinks(temporary)
        if (path.exists() || temporary.exists()) throw IOException("A PAKE verifier already exists or requires recovery")
        val plain = ByteBuffer.allocate(RecordOffset + VerifierBytes).put(plainMagic)
            .put(decodeHex(registration)).put(ownerDigest(owner)).put(decodeHex(parametersDigest)).put(record).array()
        val wrapped = try {
            protect(plain).also {
                if (it === plain || it.size !in 1..MaximumFileBytes - HeaderBytes)
                    throw IOException("Invalid protected PAKE verifier")
            }
        } finally { plain.fill(0) }
        NextCoreStateStore.writeOwnedDocument(path, fileMagic + byteArrayOf(1) + wrapped)
    }

    fun read(path: File, registration: String, owner: String, parametersDigest: String, unprotect: (ByteArray) -> ByteArray,
        use: (ByteArray) -> Unit) {
        NextCoreStateStore.checkNoLinks(path)
        val file = path.inputStream().use { input ->
            val channel = input.channel
            val size = channel.size()
            if (size !in (HeaderBytes + 1L)..MaximumFileBytes.toLong()) throw IOException("Invalid PAKE verifier size")
            ByteBuffer.allocate(size.toInt()).apply {
                while (hasRemaining()) if (channel.read(this) < 0) throw IOException("Truncated PAKE verifier")
            }.array()
        }
        if (!file.copyOfRange(0, 4).contentEquals(fileMagic) || file[4] != 1.toByte())
            throw IOException("Unsupported PAKE verifier format")
        val plain = unprotect(file.copyOfRange(HeaderBytes, file.size))
        try {
            if (plain.size != RecordOffset + VerifierBytes || !plain.copyOfRange(0, 4).contentEquals(plainMagic) ||
                !plain.copyOfRange(4, 4 + RegistrationBytes).contentEquals(decodeHex(registration)) ||
                !plain.copyOfRange(4 + RegistrationBytes, ParametersOffset).contentEquals(ownerDigest(owner)) ||
                !plain.copyOfRange(ParametersOffset, RecordOffset).contentEquals(decodeHex(parametersDigest))
            ) throw IOException("PAKE verifier scope or registered parameters differ")
            val record = plain.copyOfRange(RecordOffset, plain.size)
            try { use(record) } finally { record.fill(0) }
        } finally { plain.fill(0) }
    }

    private fun decodeHex(hex: String) = ByteArray(hex.length / 2) { index ->
        hex.substring(index * 2, index * 2 + 2).toInt(16).toByte()
    }

    private fun ownerDigest(owner: String) = MessageDigest.getInstance("SHA-256").digest(owner.encodeToByteArray())
}
