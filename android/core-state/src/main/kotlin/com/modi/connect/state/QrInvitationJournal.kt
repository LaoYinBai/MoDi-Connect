package com.modi.connect.state

import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** The exact scope an authenticated QR responder asks its local invitation owner to settle. */
data class QrInvitationUse(val invitationId: String, val verifiedPeer: String, val attempt: String,
    val bindingDigest: String, val mode: Byte, val expiresAt: Long) {
    internal fun isValid() = isId(invitationId) && isId(attempt) &&
        StoredTrustDomain.isFingerprint(verifiedPeer) && StoredTrustDomain.isFingerprint(bindingDigest) &&
        mode in 1..2 && expiresAt > 0

    private fun isId(value: String) =
        value.length == 32 && value.all { it in '0'..'9' || it in 'a'..'f' } && value.any { it != '0' }
}

/** Bounded consumption receipts under the same exclusive profile owner as the trust state. */
internal object QrInvitationJournal {
    private const val HeaderBytes = 15
    private const val ReceiptBytes = 105
    private const val MaximumReceipts = 256
    private const val MaximumLifetimeSeconds = 900
    private val magic = "MQRC".encodeToByteArray()

    fun tryConsume(path: File, use: QrInvitationUse, now: Long): Boolean {
        if (!use.isValid() || now <= 0 || use.expiresAt <= now || use.expiresAt - now > MaximumLifetimeSeconds) return false
        val (observed, receipts) = read(path)
        if (now < observed) return false
        receipts.firstOrNull { it.invitationId == use.invitationId }?.let { return it == use }
        receipts.removeAll { it.expiresAt <= now }
        if (receipts.size == MaximumReceipts) return false
        receipts.add(use)
        val output = ByteBuffer.allocate(HeaderBytes + receipts.size * ReceiptBytes).order(ByteOrder.LITTLE_ENDIAN)
        output.put(magic).put(1).putLong(now).putShort(receipts.size.toShort())
        for (item in receipts) {
            output.put(decodeHex(item.invitationId)).put(decodeHex(item.verifiedPeer))
                .put(decodeHex(item.attempt)).put(decodeHex(item.bindingDigest)).put(item.mode).putLong(item.expiresAt)
        }
        // A .new file precedes move/acknowledgement. The committed ledger remains authoritative.
        val temporary = File(path.path + ".new")
        NextCoreStateStore.checkNoLinks(temporary)
        if (temporary.exists() && !temporary.delete()) throw IOException("Cannot discard uncommitted QR consumption evidence")
        NextCoreStateStore.writeOwnedDocument(path, output.array())
        return true
    }

    private fun read(path: File): Pair<Long, MutableList<QrInvitationUse>> {
        NextCoreStateStore.checkNoLinks(path)
        if (!path.exists()) return 0L to mutableListOf()
        val buffer = path.inputStream().use { stream ->
            val channel = stream.channel
            val size = channel.size()
            if (size !in HeaderBytes.toLong()..(HeaderBytes + MaximumReceipts * ReceiptBytes).toLong())
                throw IOException("Invalid QR consumption ledger size")
            ByteBuffer.allocate(size.toInt()).order(ByteOrder.LITTLE_ENDIAN).apply {
                while (hasRemaining()) if (channel.read(this) < 0) throw IOException("Truncated QR consumption ledger")
                flip()
            }
        }
        if (!ByteArray(4).also { buffer.get(it) }.contentEquals(magic) || buffer.get() != 1.toByte())
            throw IOException("Invalid QR consumption ledger")
        val observed = buffer.long
        val count = buffer.short.toUShort().toInt()
        if (observed <= 0 || count !in 1..MaximumReceipts || buffer.remaining() != count * ReceiptBytes)
            throw IOException("Invalid QR consumption budget")
        val ids = HashSet<String>()
        fun hex(size: Int) = ByteArray(size).also { buffer.get(it) }.joinToString("") {
            it.toUByte().toString(16).padStart(2, '0')
        }
        val receipts = MutableList(count) {
            val item = QrInvitationUse(hex(16), hex(32), hex(16), hex(32), buffer.get(), buffer.long)
            if (!item.isValid() || item.expiresAt <= observed || item.expiresAt - observed > MaximumLifetimeSeconds ||
                !ids.add(item.invitationId)
            ) throw IOException("Invalid QR consumption evidence")
            item
        }
        return observed to receipts
    }

    private fun decodeHex(value: String) = ByteArray(value.length / 2) { index ->
        value.substring(index * 2, index * 2 + 2).toInt(16).toByte()
    }
}
