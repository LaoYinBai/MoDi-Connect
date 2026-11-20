package com.modi.connect.state

import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

internal enum class TrustBackupKind(val wire: Byte, val magic: String, val purpose: String) {
    Configuration(1, "MTCB", "configuration"),
    Recovery(2, "MTRB", "identity-recovery"),
}

/** Purpose-separated encrypted and signed portable trust objects. */
internal object TrustBackupEnvelope {
    private const val headerBytes = 54
    private const val signedHeaderBytes = 135
    const val maxPayload = 131072
    private const val signatureBytes = 64
    private const val tagBytes = 16
    private const val signedOverhead = signedHeaderBytes + 2 + signatureBytes
    const val maxFileBytes = headerBytes + signedOverhead + maxPayload + tagBytes
    private val random = SecureRandom()

    fun seal(kind: TrustBackupKind, domain: StoredTrustDomain, payload: ByteArray, backupKey: ByteArray,
        sign: (ByteArray) -> ByteArray): ByteArray {
        checkKey(backupKey)
        if (payload.size > maxPayload) throw IOException("Trust backup exceeds its payload budget")
        val signed = buffer(signedOverhead + payload.size)
        try {
            signed.putShort(1).put(randomBytes(16)).put(kind.wire).put(decodeHex(domain.id)).putLong(domain.rootRevision)
                .putShort(1).putShort(32).put(decodeHex(domain.publicKey)).putInt(payload.size).put(hash(payload))
                .putInt(payload.size).put(payload)
            val signature = sign(signatureMessage(signed.array()))
            check(signature.size == signatureBytes) { "Invalid trust backup signature size" }
            signed.putShort(signatureBytes.toShort()).put(signature)
            val fileHeader = buffer(headerBytes).put(kind.magic.encodeToByteArray()).put(1).put(1).put(randomBytes(44)).putInt(signed.capacity()).array()
            return fileHeader + cipher(kind, Cipher.ENCRYPT_MODE, backupKey, fileHeader).doFinal(signed.array())
        } finally {
            signed.array().fill(0)
        }
    }

    fun <T> open(kind: TrustBackupKind, file: ByteArray, backupKey: ByteArray, pinnedDomain: StoredTrustDomain,
        verify: (ByteArray, ByteArray, ByteArray) -> Boolean, decode: (ByteBuffer) -> T): T {
        checkKey(backupKey)
        if (file.size !in (headerBytes + signedOverhead + tagBytes)..maxFileBytes ||
            !file.copyOfRange(0, 4).contentEquals(kind.magic.encodeToByteArray()) || file[4] != 1.toByte() || file[5] != 1.toByte()
        ) throw IOException("Unsupported trust backup purpose or format")
        val length = buffer(file).getInt(50)
        if (length != file.size - headerBytes - tagBytes) throw IOException("Trust backup length mismatch")
        val signed = cipher(kind, Cipher.DECRYPT_MODE, backupKey, file.copyOf(headerBytes)).doFinal(file, headerBytes, length + tagBytes)
        try {
            val header = buffer(signed)
            val publicKey = pinnedDomain.authorityKey()
            val payloadBytes = header.getInt(95)
            if (header.getShort(0) != 1.toShort() || signed.copyOfRange(2, 18).all { it == 0.toByte() } || signed[18] != kind.wire ||
                !signed.copyOfRange(19, 51).contentEquals(decodeHex(pinnedDomain.id)) || header.getLong(51) != pinnedDomain.rootRevision ||
                header.getShort(59) != 1.toShort() || header.getShort(61) != 32.toShort() ||
                !signed.copyOfRange(63, 95).contentEquals(publicKey) || payloadBytes != length - signedOverhead ||
                header.getInt(131) != payloadBytes || header.getShort(length - signatureBytes - 2) != signatureBytes.toShort()
            ) throw IOException("Trust backup authority, kind or length mismatch")
            val digest = MessageDigest.getInstance("SHA-256").apply { update(signed, signedHeaderBytes, payloadBytes) }.digest()
            if (!MessageDigest.isEqual(digest, signed.copyOfRange(99, 131)) ||
                !verify(publicKey, signatureMessage(signed), signed.copyOfRange(length - signatureBytes, length))
            ) throw IOException("Trust backup signature or digest verification failed")
            return decode(ByteBuffer.wrap(signed, signedHeaderBytes, payloadBytes).order(ByteOrder.LITTLE_ENDIAN))
        } finally { signed.fill(0) }
    }

    private fun checkKey(key: ByteArray) {
        require(key.size == 32 && key.any { it != 0.toByte() }) { "A 32-byte backup key is required" }
    }

    private fun cipher(kind: TrustBackupKind, mode: Int, backupKey: ByteArray, header: ByteArray): Cipher {
        // RFC 5869 extract followed by a single SHA-256 expand block (32 output bytes).
        val hmac = Mac.getInstance("HmacSHA256")
        hmac.init(SecretKeySpec(header, 6, 32, "HmacSHA256"))
        val prk = hmac.doFinal(backupKey)
        val key = try {
            hmac.init(SecretKeySpec(prk, "HmacSHA256"))
            hmac.update("MoDi/NextCore2/trust-backup/${kind.purpose}/1".encodeToByteArray())
            hmac.doFinal(byteArrayOf(1))
        } finally { prk.fill(0) }
        return try {
            Cipher.getInstance("AES/GCM/NoPadding").apply {
                init(mode, SecretKeySpec(key, "AES"), GCMParameterSpec(128, header, 38, 12))
                updateAAD(header)
            }
        } finally { key.fill(0) }
    }

    private fun signatureMessage(header: ByteArray): ByteArray {
        val label = "MoDi/NextCore2/trust-transfer/1".encodeToByteArray()
        val output = buffer(label.size + 129 + 40).putInt(label.size).put(label)
        fun field(index: Int, size: Int) { output.putInt(size).put(header, index, size) }
        field(0, 2); field(2, 16); field(18, 1); field(19, 32); field(51, 8); field(59, 2)
        field(63, 32); field(95, 4); field(99, 32)
        check(!output.hasRemaining())
        return output.array()
    }

    private fun randomBytes(size: Int) = ByteArray(size).also(random::nextBytes)
    private fun hash(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes)
    private fun buffer(size: Int) = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)
    private fun buffer(bytes: ByteArray) = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
    private fun decodeHex(hex: String) = ByteArray(hex.length / 2) { index -> hex.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
}
