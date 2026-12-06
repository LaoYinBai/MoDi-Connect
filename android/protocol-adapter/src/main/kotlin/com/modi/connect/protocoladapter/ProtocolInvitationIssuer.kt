package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.protocols.ProtocolAuthorizationMode
import com.modi.connect.core.protocols.ProtocolInvitationDocument
import com.modi.connect.core.protocols.ProtocolInvitationEndpoint
import kotlinx.coroutines.delay
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
import java.time.Instant

/** Owns local invitations until their scope ends, they expire, or they are durably consumed. */
internal class ProtocolInvitationIssuer(
    private val peer: PeerId,
    private val readPublicKey: () -> ByteArray,
    private val clock: () -> Instant,
) {
    private class Entry(val carrier: ByteArray, val expiry: Long, val mode: Byte)
    private val gate = Any()
    private val entries = mutableMapOf<String, Entry>()
    private val random = SecureRandom()

    fun issue(endpoints: List<ProtocolInvitationEndpoint>, expires: Instant, scope: IResourceScope,
        mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm): ProtocolInvitationDocument {
        val now = clock().epochSecond
        val expiry = expires.epochSecond
        require(expiry > now && expiry - now <= 600) { "Invalid invitation expiry" }
        val modeByte: Byte = if (mode == ProtocolAuthorizationMode.Temporary) 2 else 1
        val id = ByteArray(16).also(random::nextBytes)
        val secret = ByteArray(32).also(random::nextBytes)
        val key = ProtocolHostPairingMaterial.hex(id)
        val carrier = try { ProtocolInvitationCarrier.encode(peer, readPublicKey(), id, secret, expiry, endpoints, modeByte) }
        finally { secret.fill(0) }

        return synchronized(gate) {
            try {
                prune(now)
                check(entries.size < 128) { "Invitation capacity exceeded" }
                scope.defer { revoke(key) }
                scope.launch {
                    try { delay((expiry - now) * 1000) }
                    finally { revoke(key) }
                }
                val presentation = ProtocolInvitationCarrier.present(carrier)
                check(entries.putIfAbsent(key, Entry(carrier, expiry, modeByte)) == null) { "Duplicate invitation ID" }
                ProtocolInvitationDocument(presentation, Instant.ofEpochSecond(expiry))
            } catch (error: Throwable) {
                carrier.fill(0)
                throw error
            }
        }
    }

    fun borrowMaterial(registration: String, expectedMode: Byte? = null): ByteArray? = synchronized(gate) {
        val now = clock().epochSecond
        prune(now)
        entries[registration]?.takeIf { expectedMode == null || it.mode == expectedMode }?.let { entry ->
            ByteBuffer.allocate(Long.SIZE_BYTES + entry.carrier.size).order(ByteOrder.LITTLE_ENDIAN)
                .putLong(now).put(entry.carrier).array()
        }
    }

    fun consume(request: ProtocolHostPairingRequest,
        persist: (ProtocolHostPairingRequest, Long, Long) -> Boolean): Boolean = synchronized(gate) {
        val now = clock().epochSecond
        prune(now)
        val entry = entries[request.registrationId] ?: return false
        if (!persist(request, entry.expiry, now)) return false
        revoke(request.registrationId)
        true
    }

    fun revokeAll() = synchronized(gate) {
        entries.values.forEach { it.carrier.fill(0) }
        entries.clear()
    }

    private fun prune(now: Long) {
        entries.filterValues { it.expiry <= now }.keys.forEach(::revoke)
    }

    private fun revoke(id: String) = synchronized(gate) { entries.remove(id)?.carrier?.fill(0); Unit }
}
