package com.modi.connect.protocoladapter

import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal data class ProtocolHostGrant(
    val authorization: ByteArray,
    val revision: Long,
    val deadlineUs: Long,
    val permissionDigest: ByteArray,
) {
    fun sameAs(other: ProtocolHostGrant): Boolean =
        authorization.contentEquals(other.authorization) && revision == other.revision &&
            deadlineUs == other.deadlineUs && permissionDigest.contentEquals(other.permissionDigest)
}

/** Transfers the native evidence to host policy, which owns authorization and durability. */
internal class ProtocolHostAdmission(private val io: ProtocolHostIo, instance: ByteArray) {
    private val owner = instance.copyOf()
    init { require(owner.size == 16) }
    fun owns(instance: ByteArray): Boolean = owner.contentEquals(instance)

    class Request internal constructor(
        internal val owner: ProtocolHostAdmission,
        internal val operation: Long,
        private val logical: ByteArray,
        private val peer: ByteArray,
        val identityAlgorithm: Int,
        private val key: ByteArray,
        val entry: Int,
        val mode: Int,
        private val binding: ByteArray,
        private val proof: ByteArray,
        val deadlineUs: Long,
        private val grant: ProtocolHostGrant?,
    ) {
        val prepared get() = grant?.copy(authorization = grant.authorization.copyOf(),
            permissionDigest = grant.permissionDigest.copyOf())
        val mechanismDigest get() = proof.copyOf()
        val remotePeer get() = peer.copyOf()
        val logicalSession get() = logical.copyOf()
        val publicKey get() = key.copyOf()
        val bindingDigest get() = binding.copyOf()
    }

    fun read(output: ByteArray): Request {
        val input = ByteBuffer.wrap(output).order(ByteOrder.LITTLE_ENDIAN)
        if (output.size !in 232..400 || input.short.toInt() != 1 || input.short.toInt() != 3)
            throw IOException("Invalid native admission envelope")
        input.position(12)
        fun readBytes(count: Int): ByteArray = ByteArray(count).also { input.get(it) }
        if (!readBytes(16).contentEquals(owner) || input.int != output.size - 32)
            throw IOException("Admission belongs to another owner")
        val operation = input.long
        val kind = input.get().toInt()
        val logical = readBytes(16)
        val peer = readBytes(32)
        val algorithm = input.short.toInt() and 65535
        val keySize = input.short.toInt() and 65535
        if (operation == 0L || kind !in 1..2 || algorithm == 0 || keySize !in 1..64 ||
            input.remaining() != keySize + 138
        ) throw IOException("Invalid native admission scope")
        val key = readBytes(keySize)
        val entry = input.get().toInt()
        val mode = input.get().toInt()
        val binding = readBytes(32)
        val proof = readBytes(32)
        val deadline = input.long
        val auth = readBytes(16)
        val revision = input.long
        val grantDeadline = input.long
        val permissions = readBytes(32)
        if (entry !in 1..4 || mode !in 1..2 || deadline == 0L || logical.all { it == 0.toByte() } ||
            peer.all { it == 0.toByte() }
        ) throw IOException("Invalid native admission evidence")
        val prepared = when (kind) {
            1 -> {
                if (auth.any { it != 0.toByte() } || revision != 0L || grantDeadline != 0L ||
                    permissions.any { it != 0.toByte() }
                ) throw IOException("Evaluation cannot carry a prepared grant")
                null
            }
            else -> {
                if (auth.all { it == 0.toByte() } || revision == 0L || grantDeadline == 0L)
                    throw IOException("Commit is missing the prepared grant")
                ProtocolHostGrant(auth, revision, grantDeadline, permissions)
            }
        }
        return Request(this, operation, logical, peer, algorithm, key, entry, mode, binding, proof, deadline, prepared)
    }

    fun approve(request: Request, grant: ProtocolHostGrant, now: Long): ByteArray {
        require(request.owner === this && java.lang.Long.compareUnsigned(now, request.deadlineUs) < 0)
        require(grant.authorization.size == 16 && grant.authorization.any { it != 0.toByte() } &&
            grant.revision != 0L && grant.permissionDigest.size == 32 &&
            java.lang.Long.compareUnsigned(now, grant.deadlineUs) < 0)
        require(request.prepared?.sameAs(grant) != false) { "Commit must echo the prepared grant" }
        val response = ByteBuffer.allocate(106).order(ByteOrder.LITTLE_ENDIAN)
        response.putLong(request.operation).put(0).put(grant.authorization).putLong(grant.revision)
            .put(request.mode.toByte()).putLong(grant.deadlineUs).put(grant.permissionDigest).put(request.mechanismDigest)
        return io.command(9, response.array())
    }

    fun decline(request: Request, outcome: Int): ByteArray {
        require(request.owner === this && outcome in 1..4)
        return io.command(9, ByteBuffer.allocate(106).order(ByteOrder.LITTLE_ENDIAN)
            .putLong(request.operation).put(outcome.toByte()).array())
    }
}
