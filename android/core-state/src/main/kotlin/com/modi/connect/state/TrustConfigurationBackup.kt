package com.modi.connect.state

import java.io.IOException
import java.nio.BufferUnderflowException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.CharBuffer
import java.nio.charset.CharacterCodingException
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Collections
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Authenticated configuration-only files. Live grants and private keys are outside this format. */
internal object TrustConfigurationBackup {
    private const val headerBytes = 54
    private const val signedHeaderBytes = 135
    private const val maxPayload = 131072
    private const val signatureBytes = 64
    private const val tagBytes = 16
    private const val signedOverhead = signedHeaderBytes + 2 + signatureBytes
    const val maxFileBytes = headerBytes + signedOverhead + maxPayload + tagBytes
    private val magic = "MTCB".encodeToByteArray()
    private val random = SecureRandom()

    fun seal(snapshot: TrustConfigurationSnapshot, backupKey: ByteArray, sign: (ByteArray) -> ByteArray): ByteArray {
        checkKey(backupKey)
        val payload = encodePayload(snapshot)
        val signed = buffer(signedOverhead + payload.size)
        try {
            signed.putShort(1).put(randomBytes(16)).put(1).put(decodeHex(snapshot.domain.id)).putLong(snapshot.domain.rootRevision)
                .putShort(1).putShort(32).put(decodeHex(snapshot.domain.publicKey)).putInt(payload.size).put(hash(payload))
                .putInt(payload.size).put(payload)
            val signature = sign(signatureMessage(signed.array()))
            check(signature.size == signatureBytes) { "Invalid trust backup signature size" }
            signed.putShort(signatureBytes.toShort()).put(signature)
            val fileHeader = buffer(headerBytes).put(magic).put(1).put(1).put(randomBytes(44)).putInt(signed.capacity()).array()
            return fileHeader + cipher(Cipher.ENCRYPT_MODE, backupKey, fileHeader).doFinal(signed.array())
        } finally {
            payload.fill(0)
            signed.array().fill(0)
        }
    }

    fun open(file: ByteArray, backupKey: ByteArray, pinnedDomain: StoredTrustDomain,
        verify: (ByteArray, ByteArray, ByteArray) -> Boolean): TrustConfigurationSnapshot {
        checkKey(backupKey)
        if (file.size !in (headerBytes + signedOverhead + tagBytes)..maxFileBytes ||
            !file.copyOfRange(0, 4).contentEquals(magic) || file[4] != 1.toByte() || file[5] != 1.toByte()
        ) throw IOException("Unsupported trust configuration backup")
        val length = buffer(file).getInt(50)
        if (length != file.size - headerBytes - tagBytes) throw IOException("Trust backup length mismatch")
        val signed = cipher(Cipher.DECRYPT_MODE, backupKey, file.copyOf(headerBytes)).doFinal(file, headerBytes, length + tagBytes)
        try {
            val header = buffer(signed)
            val publicKey = pinnedDomain.authorityKey()
            val payloadBytes = header.getInt(95)
            if (header.getShort(0) != 1.toShort() || signed.copyOfRange(2, 18).all { it == 0.toByte() } || signed[18] != 1.toByte() ||
                !signed.copyOfRange(19, 51).contentEquals(decodeHex(pinnedDomain.id)) || header.getLong(51) != pinnedDomain.rootRevision ||
                header.getShort(59) != 1.toShort() || header.getShort(61) != 32.toShort() ||
                !signed.copyOfRange(63, 95).contentEquals(publicKey) || payloadBytes != length - signedOverhead ||
                header.getInt(131) != payloadBytes || header.getShort(length - signatureBytes - 2) != signatureBytes.toShort()
            ) throw IOException("Trust backup authority, kind or length mismatch")
            val digest = MessageDigest.getInstance("SHA-256").apply { update(signed, signedHeaderBytes, payloadBytes) }.digest()
            if (!MessageDigest.isEqual(digest, signed.copyOfRange(99, 131)) ||
                !verify(publicKey, signatureMessage(signed), signed.copyOfRange(length - signatureBytes, length))
            ) throw IOException("Trust backup signature or digest verification failed")
            return decodePayload(ByteBuffer.wrap(signed, signedHeaderBytes, payloadBytes).order(ByteOrder.LITTLE_ENDIAN), pinnedDomain)
        } finally { signed.fill(0) }
    }

    private fun checkKey(key: ByteArray) {
        require(key.size == 32 && key.any { it != 0.toByte() }) { "A 32-byte backup key is required" }
    }

    private fun cipher(mode: Int, backupKey: ByteArray, header: ByteArray): Cipher {
        // RFC 5869 extract followed by a single SHA-256 expand block (32 output bytes).
        val hmac = Mac.getInstance("HmacSHA256")
        hmac.init(SecretKeySpec(header, 6, 32, "HmacSHA256"))
        val prk = hmac.doFinal(backupKey)
        val key = try {
            hmac.init(SecretKeySpec(prk, "HmacSHA256"))
            hmac.update("MoDi/NextCore2/trust-backup/configuration/1".encodeToByteArray())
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

    private fun encodePayload(snapshot: TrustConfigurationSnapshot): ByteArray {
        val output = buffer(maxPayload)
        try {
            output.putShort(1).put(decodeHex(snapshot.sourcePeer)).putLong(snapshot.sourceRevision).putShort(snapshot.peers.size.toShort())
            for (peer in snapshot.peers) {
                output.put(decodeHex(peer.peerId)).putShort(peer.identityAlgorithm.toShort()).put(decodeHex(peer.publicKey))
                val alias = peer.alias?.let { Charsets.UTF_8.newEncoder().encode(CharBuffer.wrap(it)) }
                output.putShort(alias?.remaining()?.toShort() ?: (-1).toShort())
                if (alias != null) output.put(alias)
            }
            output.putShort(snapshot.grants.size.toShort())
            for (grant in snapshot.grants) output.put(decodeHex(grant.peerId)).put(decodeHex(grant.issuerPeer))
                .putLong(grant.revision).put(decodeHex(grant.permissionDigest))
            output.putShort(snapshot.revokedPeers.size.toShort())
            for (revoked in snapshot.revokedPeers) {
                if (!StoredTrustDomain.isFingerprint(revoked)) throw IOException("Invalid trust configuration revocation")
                output.put(decodeHex(revoked))
            }
            return output.array().copyOf(output.position())
        } finally { output.array().fill(0) }
    }

    private fun decodePayload(input: ByteBuffer, domain: StoredTrustDomain): TrustConfigurationSnapshot {
        fun count(max: Int): Int = input.short.toUShort().toInt().also { if (it > max) throw IOException("Trust record count exceeds the backup budget") }
        fun fingerprint(allowZero: Boolean = false): String {
            val bytes = ByteArray(32).also(input::get)
            if (!allowZero && bytes.all { it == 0.toByte() }) throw IOException("Empty trust fingerprint")
            return bytes.joinToString("") { it.toUByte().toString(16).padStart(2, '0') }
        }
        try {
            if (input.short != 1.toShort()) throw IOException("Unsupported trust configuration schema")
            val source = fingerprint()
            val revision = input.long
            if (revision <= 0 || source == domain.authorityPeer) throw IOException("Invalid trust configuration source")
            val peerIds = mutableSetOf<String>()
            val peers = List(count(128)) {
                val peer = fingerprint()
                val algorithm = input.short.toUShort().toInt()
                val key = fingerprint()
                val size = input.short.toUShort().toInt()
                if (size != 65535 && size > 512) throw IOException("Trust alias exceeds the backup budget")
                val alias = if (size == 65535) null else Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(ByteArray(size).also(input::get))).toString()
                if (algorithm != 1 || peer == source || !peerIds.add(peer) || alias != null && (alias.length > 128 || alias.any(Char::isISOControl)))
                    throw IOException("Invalid trust configuration peer")
                TrustConfigurationPeer(peer, algorithm, key, alias)
            }
            val seenGrants = mutableSetOf<TrustConfigurationGrant>()
            val grants = List(count(128)) {
                val grant = TrustConfigurationGrant(fingerprint(), fingerprint(), input.long, fingerprint(allowZero = true))
                if (grant.peerId !in peerIds || (grant.issuerPeer != domain.authorityPeer && grant.issuerPeer !in peerIds) ||
                    grant.peerId == grant.issuerPeer || grant.revision <= 0 || !seenGrants.add(grant)
                ) throw IOException("Invalid trust configuration grant")
                grant
            }
            val seenRevoked = mutableSetOf<String>()
            val revoked = List(count(256)) {
                fingerprint().also { if (it == source || it in peerIds || !seenRevoked.add(it)) throw IOException("Invalid trust configuration revocation") }
            }
            if (input.hasRemaining()) throw IOException("Trailing trust configuration data")
            return TrustConfigurationSnapshot(1, source, revision, domain, Collections.unmodifiableList(peers),
                Collections.unmodifiableList(grants), Collections.unmodifiableList(revoked))
        } catch (error: BufferUnderflowException) {
            throw IOException("Truncated trust configuration payload", error)
        } catch (error: CharacterCodingException) {
            throw IOException("Malformed trust configuration text", error)
        }
    }

    private fun randomBytes(size: Int) = ByteArray(size).also(random::nextBytes)
    private fun hash(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes)
    private fun buffer(size: Int) = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)
    private fun buffer(bytes: ByteArray) = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)
    private fun decodeHex(hex: String) = ByteArray(hex.length / 2) { index -> hex.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
}
