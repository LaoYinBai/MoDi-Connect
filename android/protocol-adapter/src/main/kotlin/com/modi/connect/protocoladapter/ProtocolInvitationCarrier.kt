package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.protocols.ProtocolInvitationEndpoint
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.Base64

/** Encodes the approved dynamic invitation carrier inside the protocol adapter. */
internal object ProtocolInvitationCarrier {
    private const val PREFIX = "modi://pair/1/"

    fun encode(peer: PeerId, publicKey: ByteArray, id: ByteArray, secret: ByteArray, expires: Long,
        endpoints: List<ProtocolInvitationEndpoint>, mode: Byte = 1): ByteArray {
        require(peer.value.length == 64 && peer.value.all { it in '0'..'9' || it in 'a'..'f' }) {
            "Invalid invitation peer"
        }
        val target = ByteArray(32) { index -> peer.value.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
        require(publicKey.size == 32 && id.size == 16 && secret.size == 32 &&
            expires > 0 && mode.toInt() in 1..2 && endpoints.size in 1..8 && endpoints.distinct().size == endpoints.size
        ) { "Invalid invitation fields" }
        val hints = endpoints.map {
            it.provider.value.encodeToByteArray(throwOnInvalidSequence = true) to
                it.endpoint.value.encodeToByteArray(throwOnInvalidSequence = true)
        }
        val length = 127 + hints.sumOf { (provider, address) -> 4 + provider.size + address.size }
        require(length <= 4096 && hints.all { (provider, address) ->
            provider.size in 1..64 && address.size in 1..512
        }) { "Invalid invitation endpoint size" }

        val buffer = ByteBuffer.allocate(length).order(ByteOrder.LITTLE_ENDIAN)
        buffer.put(1).put(target).putShort(1).putShort(publicKey.size.toShort()).put(publicKey)
        buffer.put(id).put(secret).putLong(expires).put(mode).put(hints.size.toByte())
        hints.forEach { (provider, address) ->
            buffer.putShort(provider.size.toShort()).put(provider)
            buffer.putShort(address.size.toShort()).put(address)
        }
        return buffer.array()
    }

    fun present(carrier: ByteArray): String = PREFIX + Base64.getUrlEncoder().withoutPadding().encodeToString(carrier)
}
