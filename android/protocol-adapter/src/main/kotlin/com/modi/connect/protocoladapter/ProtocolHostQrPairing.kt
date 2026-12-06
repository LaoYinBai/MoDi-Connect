package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId

/** Supplies scoped material and correlates durable consumption with the native QR admission. */
internal class ProtocolHostQrPairing(
    private val io: ProtocolHostIo,
    private val registration: String,
    private val expectedPeer: PeerId?,
    private val fetch: (ProtocolHostPairingRequest) -> ByteArray?,
    private val consume: ((ProtocolHostPairingRequest) -> Boolean)?,
    private val expectedMode: Int,
) {
    constructor(
        io: ProtocolHostIo,
        registration: String,
        expectedPeer: PeerId?,
        fetch: (ProtocolHostPairingRequest) -> ByteArray?,
        consume: ((ProtocolHostPairingRequest) -> Boolean)?,
    ) : this(io, registration, expectedPeer, fetch, consume, 1)
    private var fetched: ProtocolHostPairingRequest? = null
    private var consumed = false

    fun complete(output: ByteArray, now: Long): ProtocolHostReceipt {
        val kind: Byte = if (ProtocolHostPairingMaterial.matches(output, 1, 1)) 1 else 2
        val request = ProtocolHostPairingMaterial.read(io, output, 1, kind)
        val allowed = java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0 &&
            request.registrationId == registration && (expectedPeer == null || request.peer == expectedPeer)

        if (kind == 1.toByte()) {
            val material = if (allowed && fetched == null) fetch(request) else null
            if (material == null) return ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 1, byteArrayOf()))
            try {
                return ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 1, material), sensitive = true) {
                    fetched = request
                }
            } finally { material.fill(0) }
        }

        val prior = fetched
        val accepted = allowed && !consumed && prior != null && request.operation != prior.operation &&
            request.peer == prior.peer && request.attempt == prior.attempt && request.bindingDigest == prior.bindingDigest &&
            consume?.invoke(request) == true
        // A durable consume remains spent even if the native receipt is delayed or dropped.
        if (accepted) consumed = true
        return ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, request.operation, 1, byteArrayOf(if (accepted) 1 else 0)))
    }

    fun matchesAdmission(request: ProtocolHostAdmission.Request): Boolean {
        val prior = fetched ?: return false
        return (consume == null || consumed) && request.entry == 1 && request.mode == expectedMode &&
            prior.peer == request.remotePeer.toProtocolPeerId() &&
            prior.bindingDigest == ProtocolHostPairingMaterial.hex(request.bindingDigest)
    }

    companion object {
        fun isQr(output: ByteArray) = ProtocolHostPairingMaterial.matches(output, 1, 1) ||
            ProtocolHostPairingMaterial.matches(output, 1, 2)
    }
}
