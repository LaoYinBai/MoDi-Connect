package com.modi.connect.state

import com.modi.connect.core.trust.TrustSecretPassphrase
import com.modi.connect.core.trust.TrustTransferPayloadKind
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException
import java.security.SecureRandom
import java.util.Arrays
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/** User passphrase-hardened outer KDF/context envelope wrapping authenticated MTCB/MTRB payloads.
 * Enforces bounded PBKDF2-HMAC-SHA256 iterations and header-bound HKDF domain separation; never logs passphrases. */
internal object TrustPassphraseBackup {
    const val minKdfIterations = 100_000
    const val defaultKdfIterations = 210_000
    const val maxKdfIterations = 600_000
    private const val outerHeaderBytes = 43 // 4 magic + 1 ver + 1 kind + 1 kdfId + 4 iterations + 32 salt
    private const val saltBytes = 32
    private const val envelopeVersion: Byte = 1
    private const val kdfPbkdf2Sha256: Byte = 1
    val maxEnvelopeBytes = outerHeaderBytes + TrustBackupEnvelope.maxFileBytes
    private val magic = "MTKP".toByteArray(Charsets.US_ASCII)
    private val hkdfInfoPrefix = "MoDi/NextCore2/passphrase-backup/v1".toByteArray(Charsets.US_ASCII)

    fun wrapWithPassphrase(
        kind: TrustTransferPayloadKind,
        passphrase: TrustSecretPassphrase,
        iterations: Int,
        sealInnerWithDerivedKey: (ByteArray) -> ByteArray,
    ): ByteArray {
        validateIterations(iterations)
        val outerHeader = ByteArray(outerHeaderBytes)
        System.arraycopy(magic, 0, outerHeader, 0, 4)
        outerHeader[4] = envelopeVersion
        outerHeader[5] = encodeKind(kind)
        outerHeader[6] = kdfPbkdf2Sha256
        ByteBuffer.wrap(outerHeader, 7, 4).order(ByteOrder.LITTLE_ENDIAN).putInt(iterations)
        val salt = ByteArray(saltBytes).also { SecureRandom().nextBytes(it) }
        System.arraycopy(salt, 0, outerHeader, 11, saltBytes)

        val derivedKey = deriveEnvelopeKey(passphrase, outerHeader, iterations)
        return try {
            val inner = sealInnerWithDerivedKey(derivedKey)
            ByteArray(outerHeaderBytes + inner.size).also { out ->
                System.arraycopy(outerHeader, 0, out, 0, outerHeaderBytes)
                System.arraycopy(inner, 0, out, outerHeaderBytes, inner.size)
            }
        } finally {
            Arrays.fill(derivedKey, 0.toByte())
        }
    }

    fun <T> unwrapWithPassphrase(
        expectedKind: TrustTransferPayloadKind,
        envelope: ByteArray,
        passphrase: TrustSecretPassphrase,
        openInnerWithDerivedKey: (ByteArray, ByteArray) -> T,
    ): T {
        val iterations = inspectEnvelopeHeader(expectedKind, envelope)
        val outerHeader = envelope.copyOfRange(0, outerHeaderBytes)
        val inner = envelope.copyOfRange(outerHeaderBytes, envelope.size)
        val derivedKey = deriveEnvelopeKey(passphrase, outerHeader, iterations)
        return try {
            openInnerWithDerivedKey(inner, derivedKey)
        } catch (_: GeneralSecurityException) {
            throw IOException("Backup passphrase or integrity verification failed.")
        } finally {
            Arrays.fill(derivedKey, 0.toByte())
        }
    }

    fun inspectEnvelopeHeader(expectedKind: TrustTransferPayloadKind, envelope: ByteArray): Int {
        if (envelope.size <= outerHeaderBytes + 64 || envelope.size > maxEnvelopeBytes ||
            !envelope.copyOfRange(0, 4).contentEquals(magic) ||
            envelope[4] != envelopeVersion ||
            envelope[6] != kdfPbkdf2Sha256
        ) {
            throw IOException("Unsupported passphrase backup envelope format.")
        }
        if (envelope[5] != encodeKind(expectedKind)) {
            throw IOException("Passphrase backup payload kind mismatch.")
        }
        val iterations = ByteBuffer.wrap(envelope, 7, 4).order(ByteOrder.LITTLE_ENDIAN).int
        validateIterations(iterations)
        val salt = envelope.copyOfRange(11, 11 + saltBytes)
        if (salt.all { it == 0.toByte() }) {
            throw IOException("Invalid passphrase backup KDF salt.")
        }
        val innerMagic = envelope.copyOfRange(outerHeaderBytes, outerHeaderBytes + 4)
        val expectedInner = (if (expectedKind == TrustTransferPayloadKind.ConfigurationBackup) "MTCB" else "MTRB")
            .toByteArray(Charsets.US_ASCII)
        if (!innerMagic.contentEquals(expectedInner)) {
            throw IOException("Inner backup container kind does not match outer envelope.")
        }
        return iterations
    }

    private fun validateIterations(iterations: Int) {
        if (iterations !in minKdfIterations..maxKdfIterations) {
            throw IOException("Backup KDF iteration count is outside the approved safety budget.")
        }
    }

    private fun encodeKind(kind: TrustTransferPayloadKind): Byte = when (kind) {
        TrustTransferPayloadKind.ConfigurationBackup -> 1.toByte()
        TrustTransferPayloadKind.IdentityRecoveryBundle -> 2.toByte()
    }

    private fun deriveEnvelopeKey(passphrase: TrustSecretPassphrase, outerHeader: ByteArray, iterations: Int): ByteArray {
        val salt = outerHeader.copyOfRange(11, 11 + saltBytes)
        // Standard RFC 8018 PBKDF2-HMAC-SHA256 over exact UTF-8 passphrase bytes so C# and JVM produce identical keys.
        val stretched = passphrase.useUtf8Bytes { utf8 -> pbkdf2HmacSha256(utf8, salt, iterations, 32) }
        return try {
            val info = ByteArray(hkdfInfoPrefix.size + outerHeader.size)
            System.arraycopy(hkdfInfoPrefix, 0, info, 0, hkdfInfoPrefix.size)
            System.arraycopy(outerHeader, 0, info, hkdfInfoPrefix.size, outerHeader.size)
            val derived = hkdfSha256(stretched, salt, info, 32)
            if (derived.all { it == 0.toByte() }) throw GeneralSecurityException("Derived backup key failed non-zero check.")
            derived
        } finally {
            Arrays.fill(stretched, 0.toByte())
        }
    }

    private fun pbkdf2HmacSha256(passwordUtf8: ByteArray, salt: ByteArray, iterations: Int, dkLen: Int): ByteArray {
        // Note: Java's PBEKeySpec(char[]) re-encodes UTF-8 only for BMP; implementing exact 1-block RFC 8018 HMAC-SHA256
        // directly over UTF-8 bytes guarantees 100% cross-platform byte-for-byte parity with .NET Rfc2898DeriveBytes.Pbkdf2(utf8)!
        require(dkLen == 32)
        val mac = Mac.getInstance("HmacSHA256")
        val keyBytes = if (passwordUtf8.isEmpty()) ByteArray(1) else passwordUtf8
        mac.init(SecretKeySpec(keyBytes, "HmacSHA256"))
        val blockInput = ByteArray(salt.size + 4)
        System.arraycopy(salt, 0, blockInput, 0, salt.size)
        blockInput[salt.size + 3] = 1 // INT_32_BE(1)
        var u = mac.doFinal(blockInput)
        val t = u.copyOf()
        for (i in 2..iterations) {
            val next = mac.doFinal(u)
            Arrays.fill(u, 0.toByte())
            u = next
            for (b in 0 until 32) {
                t[b] = (t[b].toInt() xor u[b].toInt()).toByte()
            }
        }
        Arrays.fill(u, 0.toByte())
        Arrays.fill(blockInput, 0.toByte())
        return t
    }

    private fun hkdfSha256(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        require(length == 32)
        val extract = Mac.getInstance("HmacSHA256")
        extract.init(SecretKeySpec(salt, "HmacSHA256"))
        val prk = extract.doFinal(ikm)
        return try {
            val expand = Mac.getInstance("HmacSHA256")
            expand.init(SecretKeySpec(prk, "HmacSHA256"))
            expand.update(info)
            expand.update(1.toByte())
            expand.doFinal()
        } finally {
            Arrays.fill(prk, 0.toByte())
        }
    }
}
