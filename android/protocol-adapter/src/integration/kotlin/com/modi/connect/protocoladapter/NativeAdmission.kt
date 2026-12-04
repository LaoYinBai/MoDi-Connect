package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.plugins.PluginInstanceId
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.time.Instant
import java.util.Base64
import java.util.UUID

internal class NativeAdmission(
    private val localPeer: PeerId,
    private val authority: IProtocolAdmissionAuthority,
    private val issuer: ProtocolInvitationIssuer,
    private val resources: IResourceScope,
    private val now: () -> Long,
) : ProtocolIntegrationAdmission {
    private val gate = Any()
    private val sessions = mutableSetOf<NativeIntegrationSession>()
    private val attempts = mutableSetOf<Job>()
    private var closed = false

    override suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage,
        owner: PluginInstanceId): IProtocolAdmissionLease = withTimeout(30_000) {
        val attempt = checkNotNull(currentCoroutineContext()[Job])
        synchronized(gate) {
            check(!closed && attempts.size < 128) { "Protocol admission capacity unavailable" }
            attempts.add(attempt)
        }
        try { admitOwned(binding, usage, owner, this) }
        finally { synchronized(gate) { attempts.remove(attempt) } }
    }

    private suspend fun admitOwned(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage,
        owner: PluginInstanceId, scope: kotlinx.coroutines.CoroutineScope): IProtocolAdmissionLease {
        require(binding == usage.binding && usage.isActive && binding.localPeer == localPeer &&
            binding.expectedPeer != localPeer && binding.attemptGeneration.value > 0 &&
            binding.connectionId.value != UUID(0, 0))
        val reader = ProtocolRecordReader(usage.descriptor.deliveryMode, minOf(65_575, usage.descriptor.maximumSendBytes)) { bytes, count, stream ->
            val hint = ProtocolSession.inspectRecord(if (bytes.size == count) bytes else bytes.copyOf(count), stream)
            val status = when (hint.status) {
                ProtocolSession.OK -> ProtocolRecordStatus.Complete
                ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
                else -> ProtocolRecordStatus.Invalid
            }
            ProtocolRecordHint(status, hint.bytes.toInt())
        }
        val cursor = NativeIntegrationSession.RecordCursor(reader, usage.receive(), scope, provisional = true)
        var session: NativeIntegrationSession? = null
        var presentation: String? = null
        try {
            val firstOffer = if (binding.incoming) cursor.take() else null
            val entry: Byte
            val logical: ByteArray
            val pin: ByteArray
            val expected: ByteArray?
            val sessionGrant: ByteArray
            val grantVersion: Long
            var registration: String? = null
            var expiresAt = 0L
            var recovery: ProtocolConfirmedAdmission? = null
            if (firstOffer != null) {
                val offer = ProtocolSession.inspectIncomingOffer(firstOffer)
                require(offer.status == ProtocolSession.OK && offer.mode == 1) {
                    "A live local QR invitation or confirmed authorization is required"
                }
                when (offer.entry) {
                    1 -> {
                        entry = 1
                        logical = offer.logicalSession()
                        pin = offer.invitation()
                        val invitationHex = ProtocolHostPairingMaterial.hex(pin)
                        registration = invitationHex
                        checkNotNull(issuer.borrowMaterial(invitationHex)) { "Invitation is no longer available" }.fill(0)
                        expected = binding.expectedPeer?.let(::decodePeer)
                        sessionGrant = newId()
                        grantVersion = 1
                    }
                    4 -> {
                        require(offer.invitation().all { it == 0.toByte() }) { "Authorized recovery cannot carry an invitation" }
                        logical = offer.logicalSession()
                        val logicalHex = ProtocolHostPairingMaterial.hex(logical)
                        val resolved = checkNotNull(authority.resolveReconnect(binding.expectedPeer, logicalHex)) {
                            "No confirmed durable authorization for incoming recovery"
                        }
                        validateConfirmedAdmission(resolved, binding.localPeer, binding.expectedPeer, logicalHex)
                        recovery = resolved
                        entry = 4
                        expected = decodePeer(resolved.verifiedPeer)
                        pin = decodeHex(resolved.publicKey, 32)
                        sessionGrant = decodeHex(resolved.authorization, 16)
                        grantVersion = resolved.revision
                    }
                    else -> throw IllegalArgumentException("A live local QR invitation or confirmed authorization is required")
                }
            } else {
                val scan = (usage as? IProtocolInvitationAdmissionUsage)?.getInvitationPresentation()
                if (scan != null) {
                    presentation = scan
                    val wall = Instant.now()
                    val target = ApprovedProtocolMetadata.previewInvitation(scan, wall)
                    require(target.expectedPeer == binding.expectedPeer && target.endpoints.any { it.provider == usage.descriptor.id }) {
                        "Invitation does not match the confirmed target"
                    }
                    val preview = ProtocolSession.inspectInvitationPresentation(scan, wall.epochSecond, 600)
                    require(preview.mode == 1)
                    entry = 1
                    expiresAt = preview.expiresUnixSeconds
                    logical = newId()
                    pin = preview.invitationId() + preview.identityKey()
                    registration = ProtocolHostPairingMaterial.hex(preview.invitationId())
                    expected = binding.expectedPeer?.let(::decodePeer)
                    sessionGrant = newId()
                    grantVersion = 1
                } else {
                    val targetPeer = checkNotNull(binding.expectedPeer) { "The selected target requires a confirmed invitation" }
                    val resolved = checkNotNull(authority.resolveReconnect(targetPeer)) {
                        "The selected target has no confirmed durable authorization"
                    }
                    validateConfirmedAdmission(resolved, binding.localPeer, targetPeer, null)
                    recovery = resolved
                    entry = 4
                    logical = decodeHex(resolved.logicalSession, 16)
                    expected = decodePeer(resolved.verifiedPeer)
                    pin = decodeHex(resolved.publicKey, 32)
                    sessionGrant = decodeHex(resolved.authorization, 16)
                    grantVersion = resolved.revision
                }
            }

            val instance = newId()
            val localKey = authority.readPublicKey()
            val pathGrant = newId()
            val config = ProtocolHostSessionConfiguration.encode(binding.incoming, entry, 1,
                decodePeer(binding.localPeer), expected, logical, instance,
                instance, localKey, pin, sessionGrant, newId(), grantVersion)
            val handoff = ProtocolUsageHandoff(usage::send)
            val io = ProtocolHostIo(instance, 1, binding.attemptGeneration.value, handoff::send, handoff::release)
            val state = ProtocolHostSessionState(instance)
            val signer = ProtocolHostSignature(io, instance, instance) { bytes -> authority.sign(localKey, bytes) }
            val qr = if (entry.toInt() == 1) ProtocolHostQrPairing(io, checkNotNull(registration), binding.expectedPeer, fetch = { request ->
                if (binding.incoming) issuer.borrowMaterial(request.registrationId) else {
                    val wall = Instant.now().epochSecond
                    if (wall >= expiresAt) null else borrowScan(checkNotNull(presentation), wall)
                }
            }, consume = if (binding.incoming) { request ->
                issuer.consume(request) { use, expiry, wall ->
                    authority.consumeInvitation(ProtocolInvitationUse(use.registrationId, use.peer, use.attempt, use.bindingDigest, expiry), wall)
                }
            } else null) else null
            val flow = createAdmissionFlow(io, state, instance, qr, recovery)
            val native = ProtocolSession.create(config)
            val audioCommands = NativeAudioChannel(io, instance, usage.descriptor.id.value, binding.incoming)
            lateinit var active: NativeIntegrationSession
            val driver = ProtocolHostDriver(io, signer, native::tryPoll, { command, at -> native.drive(command, at, 32).status }, now,
                beforePoll = { state.maintainAuthority(io, now()) ?: active.releaseClosingChannelMessage() }, qrPairing = qr) { opcode, output, at ->
                when (opcode) {
                    3 -> flow.complete(output, at)
                    5, 6, 8, 11, 12 -> active.observeChannel(opcode, output)
                    10 -> {
                        state.observe(output, at)
                        active.observeChannel(opcode, output)
                    }
                    else -> {
                        state.observe(output, at)
                        null
                    }
                }
            }
            active = NativeIntegrationSession(native, io, driver, state, handoff, reader, resources, now, binding.incoming,
                audioCommands, ::unregister)
            session = active
            register(active)
            val path = io.addPath(instance, binding.connectionId.value, usage.descriptor, byteArrayOf(1), pathGrant, 1)
            active.authenticate(path, firstOffer, cursor)
            currentCoroutineContext().ensureActive()
            return active.createHandoff(usage, owner)
        } catch (error: Throwable) {
            try { cursor.stop() } catch (cleanup: Throwable) { error.addSuppressed(cleanup) }
            try { session?.close() } catch (cleanup: Throwable) { error.addSuppressed(cleanup) }
            throw error
        } finally { presentation = null }
    }

    private fun createAdmissionFlow(io: ProtocolHostIo, state: ProtocolHostSessionState, instance: ByteArray,
        qr: ProtocolHostQrPairing?, recovery: ProtocolConfirmedAdmission?): ProtocolHostAdmissionFlow {
        return ProtocolHostAdmissionFlow(ProtocolHostAdmission(io, instance), state, evaluate = { request ->
            if (recovery != null) {
                if (qr != null || request.entry != 4 || request.mode != 1 || request.identityAlgorithm != 1 ||
                    ProtocolHostPairingMaterial.hex(request.logicalSession) != recovery.logicalSession ||
                    ProtocolHostPairingMaterial.hex(request.remotePeer) != recovery.verifiedPeer.value ||
                    ProtocolHostPairingMaterial.hex(request.publicKey) != recovery.publicKey ||
                    authority.stageReconnect(recovery) == null
                ) null
                else ProtocolHostGrant(decodeHex(recovery.authorization, 16), recovery.revision,
                    java.lang.Long.parseUnsignedLong(recovery.deadline, 16), decodeHex(recovery.permissionDigest, 32, allowZero = true))
            } else {
                val revision = if (qr?.matchesAdmission(request) == true) authority.evaluate(request.remotePeer.toProtocolPeerId()) else null
                if (revision == null || revision <= 0) null else ProtocolHostGrant(newId(), revision, -1, ByteArray(32))
            }
        }, stage = { request ->
            val grant = checkNotNull(request.prepared)
            if (recovery != null) {
                val expectedDeadline = java.lang.Long.parseUnsignedLong(recovery.deadline, 16)
                if (qr != null || request.entry != 4 || request.mode != 1 || request.identityAlgorithm != 1 ||
                    ProtocolHostPairingMaterial.hex(request.logicalSession) != recovery.logicalSession ||
                    ProtocolHostPairingMaterial.hex(request.remotePeer) != recovery.verifiedPeer.value ||
                    ProtocolHostPairingMaterial.hex(request.publicKey) != recovery.publicKey ||
                    ProtocolHostPairingMaterial.hex(grant.authorization) != recovery.authorization ||
                    grant.revision != recovery.revision || grant.deadlineUs != expectedDeadline ||
                    ProtocolHostPairingMaterial.hex(grant.permissionDigest) != recovery.permissionDigest
                ) null
                else authority.stageReconnect(recovery)?.let { commit -> { state.bindLongTermAuthority(commit()) } }
            } else {
                val confirm = authority.stage(ProtocolAdmissionEvidence(
                    ProtocolHostPairingMaterial.hex(instance), ProtocolHostPairingMaterial.hex(request.logicalSession),
                    localPeer, request.remotePeer.toProtocolPeerId(), request.identityAlgorithm,
                    ProtocolHostPairingMaterial.hex(request.publicKey), ProtocolHostPairingMaterial.hex(request.bindingDigest),
                    ProtocolHostPairingMaterial.hex(request.mechanismDigest), ProtocolHostPairingMaterial.hex(grant.authorization),
                    grant.revision, grant.deadlineUs.toULong().toString(16).padStart(16, '0'),
                    ProtocolHostPairingMaterial.hex(grant.permissionDigest),
                ))
                confirm?.let { commit -> { state.bindLongTermAuthority(commit()) } }
            }
        })
    }

    private fun validateConfirmedAdmission(admission: ProtocolConfirmedAdmission, local: PeerId,
        expectedPeer: PeerId?, expectedLogicalSession: String?) {
        require(admission.identityAlgorithm == 1 && admission.revision > 0 &&
            admission.verifiedPeer != local &&
            (expectedPeer == null || admission.verifiedPeer == expectedPeer) &&
            (expectedLogicalSession == null || admission.logicalSession == expectedLogicalSession) &&
            isLowerHex(admission.logicalSession, 32) &&
            isLowerHex(admission.verifiedPeer.value, 64) &&
            isLowerHex(admission.publicKey, 64) &&
            isLowerHex(admission.authorization, 32) &&
            isLowerHex(admission.deadline, 16) &&
            isLowerHex(admission.permissionDigest, 64, allowZero = true)
        ) { "Invalid confirmed durable admission" }
    }

    private fun isLowerHex(text: String, length: Int, allowZero: Boolean = false): Boolean =
        text.length == length && text.all { it in '0'..'9' || it in 'a'..'f' } &&
            (allowZero || text.any { it != '0' })

    private fun decodeHex(text: String, expectedBytes: Int, allowZero: Boolean = false): ByteArray {
        require(isLowerHex(text, expectedBytes * 2, allowZero))
        return ByteArray(expectedBytes) { index -> text.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
    }

    private fun register(session: NativeIntegrationSession) = synchronized(gate) {
        check(!closed && sessions.size < 128) { "Protocol session capacity unavailable" }
        sessions.add(session)
        Unit
    }

    private fun unregister(session: NativeIntegrationSession) {
        synchronized(gate) { sessions.remove(session) }
    }

    override fun isCurrent(binding: ProtocolSessionBinding): Boolean = synchronized(gate) {
        !closed && sessions.any { it.isCurrent(binding) }
    }

    override suspend fun close() = withContext(NonCancellable) {
        val pending = synchronized(gate) {
            closed = true
            attempts.toList()
        }
        pending.forEach { it.cancel() }
        pending.forEach { it.join() }
        val owned = synchronized(gate) { sessions.toList() }
        var failure: Throwable? = null
        for (session in owned) {
            try { session.close() }
            catch (error: Throwable) {
                if (failure == null) failure = error else failure.addSuppressed(error)
            }
        }
        failure?.let { throw it }
        Unit
    }

    private fun decodePeer(peer: PeerId): ByteArray {
        val text = peer.value
        require(text.length == 64 && text.all { it in '0'..'9' || it in 'a'..'f' })
        return ByteArray(32) { index -> text.substring(index * 2, index * 2 + 2).toInt(16).toByte() }
    }

    private fun newId(): ByteArray = UUID.randomUUID().let { id ->
        ByteBuffer.allocate(16).putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).array()
    }

    private fun borrowScan(presentation: String, wall: Long): ByteArray {
        val carrier = Base64.getUrlDecoder().decode(presentation.substringAfter("modi://pair/1/"))
        return try { ByteBuffer.allocate(8 + carrier.size).order(ByteOrder.LITTLE_ENDIAN).putLong(wall).put(carrier).array() }
        finally { carrier.fill(0) }
    }
}
