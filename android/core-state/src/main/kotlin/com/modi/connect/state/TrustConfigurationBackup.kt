package com.modi.connect.state

import java.io.IOException
import java.nio.BufferUnderflowException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.CharBuffer
import java.nio.charset.CharacterCodingException
import java.util.Collections

/** Configuration-only backup payload. Live grants and private keys are outside this format. */
internal object TrustConfigurationBackup {
    const val maxFileBytes = TrustBackupEnvelope.maxFileBytes

    fun seal(snapshot: TrustConfigurationSnapshot, backupKey: ByteArray, sign: (ByteArray) -> ByteArray): ByteArray {
        val payload = encodePayload(snapshot)
        return try { TrustBackupEnvelope.seal(TrustBackupKind.Configuration, snapshot.domain, payload, backupKey, sign) }
        finally { payload.fill(0) }
    }

    fun open(file: ByteArray, backupKey: ByteArray, pinnedDomain: StoredTrustDomain,
        verify: (ByteArray, ByteArray, ByteArray) -> Boolean): TrustConfigurationSnapshot =
        TrustBackupEnvelope.open(TrustBackupKind.Configuration, file, backupKey, pinnedDomain, verify) {
            decodePayload(it, pinnedDomain)
        }

    private fun encodePayload(snapshot: TrustConfigurationSnapshot): ByteArray {
        val output = buffer(TrustBackupEnvelope.maxPayload)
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

    private fun buffer(size: Int) = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)
    private fun decodeHex(hex: String) = ByteArray(hex.length / 2) { index -> hex.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
}
