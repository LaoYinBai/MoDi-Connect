package com.modi.connect.state

import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.GeneralSecurityException

/** Portable recovery credential. The enrolled device and domain signing keys stay in their protected stores. */
internal object TrustRecoveryBackup {
    private const val keyBytes = 32
    private const val payloadBytes = 2 + 8 + keyBytes * 2
    private const val fileBytes = TrustBackupEnvelope.maxFileBytes - TrustBackupEnvelope.maxPayload + payloadBytes

    fun seal(domain: StoredTrustDomain, recovery: StoredRecoveryAuthority, backupKey: ByteArray, recoverySeed: ByteArray,
        derivePublicKey: (ByteArray) -> ByteArray, signRoot: (ByteArray) -> ByteArray): ByteArray {
        require(recoverySeed.size == keyBytes && !recoverySeed.contentEquals(backupKey)) {
            "A separate 32-byte recovery credential is required"
        }
        val seed = recoverySeed.copyOf()
        val payload = ByteBuffer.allocate(payloadBytes).order(ByteOrder.LITTLE_ENDIAN)
        try {
            val publicKey = StoredRecoveryAuthority.decode(checkNotNull(recovery.publicKey))
            requireRegisteredSeed(seed, publicKey, derivePublicKey)
            payload.putShort(1).putLong(recovery.revision).put(publicKey).put(seed)
            return TrustBackupEnvelope.seal(TrustBackupKind.Recovery, domain, payload.array(), backupKey, signRoot)
        } finally {
            seed.fill(0)
            payload.array().fill(0)
        }
    }

    fun signAdmission(domain: StoredTrustDomain, recovery: StoredRecoveryAuthority, file: ByteArray, backupKey: ByteArray,
        message: ByteArray, verify: (ByteArray, ByteArray, ByteArray) -> Boolean, derivePublicKey: (ByteArray) -> ByteArray,
        signRecovery: (ByteArray, ByteArray) -> ByteArray): ByteArray {
        if (file.size != fileBytes) throw IOException("Invalid identity recovery backup size")
        val publicKey = StoredRecoveryAuthority.decode(checkNotNull(recovery.publicKey))
        return TrustBackupEnvelope.open(TrustBackupKind.Recovery, file, backupKey, domain, verify) { payload ->
            if (payload.remaining() != payloadBytes || payload.short != 1.toShort() || payload.long != recovery.revision ||
                !ByteArray(keyBytes).also(payload::get).contentEquals(publicKey)
            ) throw IOException("Identity recovery backup belongs to another credential generation")
            val seed = ByteArray(keyBytes).also(payload::get)
            try {
                requireRegisteredSeed(seed, publicKey, derivePublicKey)
                signRecovery(seed, message).also { proof ->
                    if (proof.size != 64 || !verify(publicKey, message, proof))
                        throw GeneralSecurityException("Identity recovery signing failed")
                }
            } finally { seed.fill(0) }
        }
    }

    private fun requireRegisteredSeed(seed: ByteArray, publicKey: ByteArray, derive: (ByteArray) -> ByteArray) {
        check(derive(seed).contentEquals(publicKey)) { "Recovery credential does not match its current registration" }
    }
}
