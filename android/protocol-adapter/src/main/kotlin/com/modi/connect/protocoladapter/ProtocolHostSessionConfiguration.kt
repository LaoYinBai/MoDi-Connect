package com.modi.connect.protocoladapter

import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Encodes the host configuration passed to the native ABI's Session owner. */
internal object ProtocolHostSessionConfiguration {
    fun encode(
        incoming: Boolean, entry: Byte, mode: Byte, localPeer: ByteArray, expectedPeer: ByteArray?,
        logicalSession: ByteArray, instance: ByteArray, identityReference: ByteArray, publicKey: ByteArray,
        targetPin: ByteArray, pathGrant: ByteArray, attempt: ByteArray, grantVersion: Long = 1,
    ): ByteArray {
        require(entry in 1..4 && mode in 1..2 && localPeer.size == 32 &&
            (expectedPeer == null || expectedPeer.size == 32) && logicalSession.size == 16 && instance.size == 16 &&
            identityReference.size in 1..128 && publicKey.size == 32 &&
            targetPin.size in setOf(0, 16, 32, 48) && pathGrant.size == 16 && attempt.size == 16 &&
            grantVersion != 0L
        ) { "Invalid native Session configuration" }

        val buffer = ByteBuffer.allocate(150 + (expectedPeer?.size ?: 0) + identityReference.size + targetPin.size)
            .order(ByteOrder.LITTLE_ENDIAN)
        buffer.putShort(1).put(if (incoming) 1 else 0).put(entry).put(mode).put(localPeer)
        buffer.put(if (expectedPeer == null) 0 else 1)
        if (expectedPeer != null) buffer.put(expectedPeer)
        buffer.put(logicalSession).put(instance)
        buffer.putShort(identityReference.size.toShort()).put(identityReference)
        buffer.putShort(publicKey.size.toShort()).put(publicKey)
        buffer.putShort(targetPin.size.toShort()).put(targetPin)
        buffer.put(pathGrant).putLong(grantVersion).put(attempt).putShort(0)
        check(!buffer.hasRemaining()) { "Native Session configuration size mismatch" }
        return buffer.array()
    }
}
