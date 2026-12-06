package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelProperties
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

internal class NativeAudioChannel(
    private val io: ProtocolHostIo,
    private val instance: ByteArray,
    private val provider: String,
    incoming: Boolean,
) {
    private val providerId = provider.encodeToByteArray()
    private val sendDirection = if (incoming) 1 else 0
    private val receiveDirection = 1 - sendDirection
    val sendMask: Byte = (1 shl sendDirection).toByte()
    val receiveMask: Byte = (1 shl receiveDirection).toByte()

    data class Proposal(
        val request: Long,
        val alias: Int,
        val openId: ByteArray,
        val service: String,
        val version: String,
        val purpose: String,
        val directions: Byte,
        val initialCredit: Long,
        val proposedProviders: List<String>,
        val valid: Boolean,
    )

    fun open(
        business: UUID,
        service: String,
        version: String,
        purpose: String,
        directions: Byte,
        providers: List<String>? = null,
    ): ByteArray {
        require(business != UUID(0, 0) && directions.toInt() in 1..3) { "Invalid outgoing Channel parameters" }
        val fields = listOf(encodeIdentifier(service), encodeIdentifier(version), encodeIdentifier(purpose))
        val encodedProviders = encodeProviders(providers ?: listOf(provider))
        val receiveCredit = if ((directions.toInt() and receiveMask.toInt()) != 0) RECEIVE_CREDIT else 0L
        return command(12, 16 + fields.sumOf { 2 + it.size } + 2 + 4 + 4 + 8 + 1 +
            encodedProviders.sumOf { 2 + it.size } + 16 + 8 + 2) {
            putId(business)
            fields.forEach { putField(it) }
            put(directions).put(1).putInt(MAXIMUM_MESSAGE).putInt(0).putLong(receiveCredit)
            put(encodedProviders.size.toByte())
            encodedProviders.forEach { putField(it) }
            putId(UUID.randomUUID()).putLong(1).putShort(0)
        }
    }

    fun send(alias: Int, business: UUID, payload: ByteArray): ByteArray {
        require(alias != 0 && business != UUID(0, 0)) { "Invalid Channel owner for Send" }
        require(payload.size <= MAXIMUM_MESSAGE) { "Message exceeds native Channel limit" }
        return command(4, 28 + payload.size) { putInt(alias).putId(business).putInt(0).putInt(payload.size).put(payload) }
    }

    fun readProposal(output: ByteArray, isProviderAllowed: (String) -> Boolean = { it == provider }): Proposal {
        val body = read(5, output)
        if (body.remaining() < 42) throw IOException("Truncated incoming Channel proposal")
        val request = body.long
        val alias = body.int
        val length = body.short.toInt() and 0xffff
        if (request == 0L || alias == 0 || body.remaining() != length || length < 28 ||
            body.long == 0L || body.int != alias) throw IOException("Invalid incoming Channel correlation")
        val open = ByteArray(16).also(body::get)
        if (open.all { it == 0.toByte() }) throw IOException("Invalid incoming Channel identifier")
        ByteArray(16).also(body::get)
        val service = readIdentifier(body)
        val version = readIdentifier(body)
        val purpose = readIdentifier(body)
        if (body.remaining() < 19) throw IOException("Truncated incoming Channel limits")
        val directions = body.get()
        val delivery = body.get().toInt() and 0xff
        val maximum = body.int
        val ttl = body.int
        val initialCredit = body.long
        val providersCount = body.get().toInt() and 0xff
        val proposed = ArrayList<String>(providersCount)
        val seen = HashSet<String>()
        var uniqueProviders = providersCount in 1..16
        repeat(providersCount) {
            val entry = readIdentifier(body)
            proposed.add(entry)
            if (!seen.add(entry)) uniqueProviders = false
        }
        val matchesProvider = uniqueProviders && proposed.any(isProviderAllowed)
        if (body.remaining() < 2) throw IOException("Truncated incoming Channel properties")
        val properties = body.short.toInt() and 0xffff
        if (properties != body.remaining()) throw IOException("Invalid incoming Channel properties")

        val dirInt = directions.toInt() and 0xff
        val validCredit = if ((dirInt and sendMask.toInt()) != 0)
            java.lang.Long.compareUnsigned(initialCredit, RECEIVE_CREDIT) <= 0
        else initialCredit == 0L
        val valid = dirInt in 1..3 && delivery == 1 && maximum == MAXIMUM_MESSAGE &&
            ttl == 0 && validCredit && matchesProvider && properties == 0
        return Proposal(request, alias, open, service, version, purpose, directions, initialCredit, proposed, valid)
    }

    fun decide(
        proposal: Proposal,
        business: UUID?,
        acceptedDirections: Byte = 0,
        acceptedProviders: List<String>? = null,
    ): ByteArray {
        if (business == null) {
            return command(5, 89) {
                putLong(proposal.request).putInt(proposal.alias).put(proposal.openId)
                    .put(ByteArray(59)).putShort(6)
            }
        }
        val dirInt = acceptedDirections.toInt() and 0xff
        check(proposal.valid && business != UUID(0, 0) && dirInt in 1..3 &&
            ((proposal.directions.toInt() and dirInt) == dirInt)) {
            "Invalid Channel decision owner or directions"
        }
        val selected = acceptedProviders ?: if (provider in proposal.proposedProviders) listOf(provider) else emptyList()
        val encodedAccepted = encodeProviders(selected)
        check(selected.all { it in proposal.proposedProviders }) {
            "Accepted Channel providers must be a subset of proposed providers"
        }
        val acceptsReceive = (dirInt and receiveMask.toInt()) != 0
        val acceptsSend = (dirInt and sendMask.toInt()) != 0
        val localCredit = if (acceptsReceive) RECEIVE_CREDIT else 0L
        val remoteCredit = if (acceptsSend) proposal.initialCredit else 0L
        val credit0 = if (receiveDirection == 0) localCredit else remoteCredit
        val credit1 = if (receiveDirection == 1) localCredit else remoteCredit

        return command(5, 28 + 16 + 1 + 16 + 8 + 1 + 1 + encodedAccepted.sumOf { 2 + it.size } + 16 + 2) {
            putLong(proposal.request).putInt(proposal.alias).put(proposal.openId)
            putId(business).put(1).putId(UUID.randomUUID()).putLong(1).put(acceptedDirections)
            put(encodedAccepted.size.toByte())
            encodedAccepted.forEach { putField(it) }
            putLong(credit0).putLong(credit1).putShort(0)
        }
    }

    fun close(alias: Int, business: UUID): ByteArray =
        command(6, 24) { putInt(alias).putId(business).put(2).put(0).putShort(0) }

    fun update(alias: Int, business: UUID, properties: ChannelProperties): ByteArray {
        val snapshot = ProtocolHostChannelProperties.encode(properties)
        return command(17, 22 + snapshot.size) { putInt(alias).putId(business).putField(snapshot) }
    }

    data class Phase(val alias: Int, val phase: Int, val reason: Int)
    fun phase(output: ByteArray): Phase {
        val body = read(8, output)
        if (body.remaining() != 7) throw IOException("Invalid Channel phase")
        return Phase(body.int, body.get().toInt(), body.short.toInt() and 0xffff)
    }

    data class Notice(val scope: Int, val id: Long, val reason: Int)
    fun notice(output: ByteArray): Notice {
        val body = read(10, output)
        if (body.remaining() != 12) throw IOException("Invalid Channel notice")
        return Notice(body.get().toInt() and 0xff, body.long, body.short.toInt() and 0xffff)
    }

    data class Properties(val alias: Int, val revision: Long, val snapshot: ChannelProperties)
    fun properties(output: ByteArray): Properties {
        val body = read(11, output)
        if (body.remaining() < 15) throw IOException("Truncated Channel properties")
        val alias = body.int
        val source = body.get().toInt()
        val revision = body.long
        val size = body.short.toInt() and 0xffff
        if (alias == 0 || source != receiveDirection || revision == 0L || size != body.remaining())
            throw IOException("Invalid Channel properties")
        return Properties(alias, revision, ProtocolHostChannelProperties.decode(ByteArray(size).also(body::get)))
    }

    fun messageOwner(alias: Int, business: UUID): ProtocolHostMessage =
        ProtocolHostMessage(io, instance, alias, encodeUuid(business), receiveDirection, MAXIMUM_MESSAGE)

    fun read(opcode: Int, output: ByteArray): ByteBuffer {
        if (output.size < 32) throw IOException("Truncated Channel output")
        val envelope = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (envelope.short.toInt() != 1 || (envelope.short.toInt() and 0xffff) != opcode ||
            !output.copyOfRange(12, 28).contentEquals(instance) || envelope.getInt(28) != output.size - 32)
            throw IOException("Invalid Channel output scope")
        return envelope.position(32).slice().order(ByteOrder.LITTLE_ENDIAN)
    }

    private fun command(opcode: Int, size: Int, write: ByteBuffer.() -> Unit): ByteArray =
        io.command(opcode, ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN).apply {
            write()
            check(!hasRemaining()) { "Incomplete Channel command" }
        }.array())

    private fun encodeIdentifier(value: String): ByteArray {
        require(value.isNotEmpty() && value.none(Char::isISOControl)) { "Invalid Channel identifier" }
        return value.encodeToByteArray(throwOnInvalidSequence = true).also {
            require(it.size in 1..128) { "Invalid Channel identifier length" }
        }
    }

    private fun encodeProviders(providers: List<String>): List<ByteArray> {
        require(providers.size in 1..16) { "Channel requires 1 to 16 unique providers" }
        val seen = HashSet<String>()
        return providers.map { item ->
            require(seen.add(item)) { "Duplicate Channel provider" }
            encodeIdentifier(item)
        }
    }

    private fun readIdentifier(body: ByteBuffer): String {
        if (body.remaining() < 2) throw IOException("Truncated Channel identifier")
        val length = body.short.toInt() and 0xffff
        if (length !in 1..128 || body.remaining() < length) throw IOException("Invalid Channel identifier size")
        val bytes = ByteArray(length).also(body::get)
        val text = try { bytes.decodeToString(throwOnInvalidSequence = true) }
        catch (error: Exception) { throw IOException("Invalid Channel identifier UTF-8", error) }
        if (text.any(Char::isISOControl)) throw IOException("Invalid Channel identifier control character")
        return text
    }

    private fun encodeUuid(id: UUID): ByteArray =
        ByteBuffer.allocate(16).order(ByteOrder.BIG_ENDIAN).putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).array()

    private fun ByteBuffer.putId(id: UUID): ByteBuffer = order(ByteOrder.BIG_ENDIAN)
        .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).order(ByteOrder.LITTLE_ENDIAN)

    private fun ByteBuffer.putField(bytes: ByteArray): ByteBuffer =
        putShort(bytes.size.toShort()).put(bytes)

    companion object {
        const val MAXIMUM_MESSAGE = 4096
        const val RECEIVE_CREDIT = 8L * MAXIMUM_MESSAGE
    }
}
