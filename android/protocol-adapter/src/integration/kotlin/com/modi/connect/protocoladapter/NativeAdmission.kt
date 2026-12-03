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
            val logical: ByteArray
            val pin: ByteArray
            val registration: String
            val expiresAt: Long
            if (firstOffer != null) {
                val offer = ProtocolSession.inspectIncomingOffer(firstOffer)
                require(offer.status == ProtocolSession.OK && offer.entry == 1 && offer.mode == 1) { "A live local QR invitation is required" }
                logical = offer.logicalSession()
                pin = offer.invitation()
                registration = ProtocolHostPairingMaterial.hex(pin)
                checkNotNull(issuer.borrowMaterial(registration)) { "Invitation is no longer available" }.fill(0)
                expiresAt = 0
            } else {
                val scan = checkNotNull((usage as? IProtocolInvitationAdmissionUsage)?.getInvitationPresentation()) {
                    "The selected target requires a confirmed invitation"
                }
                presentation = scan
                val wall = Instant.now()
                val target = ApprovedProtocolMetadata.previewInvitation(scan, wall)
                require(target.expectedPeer == binding.expectedPeer && target.endpoints.any { it.provider == usage.descriptor.id }) {
                    "Invitation does not match the confirmed target"
                }
                val preview = ProtocolSession.inspectInvitationPresentation(scan, wall.epochSecond, 600)
                require(preview.mode == 1)
                expiresAt = preview.expiresUnixSeconds
                logical = newId()
                pin = preview.invitationId() + preview.identityKey()
                registration = ProtocolHostPairingMaterial.hex(preview.invitationId())
            }

            val instance = newId()
            val localKey = authority.readPublicKey()
            val pathGrant = newId()
            val config = ProtocolHostSessionConfiguration.encode(binding.incoming, 1, 1,
                decodePeer(binding.localPeer), binding.expectedPeer?.let(::decodePeer), logical, instance,
                instance, localKey, pin, pathGrant, newId())
            val handoff = ProtocolUsageHandoff(usage::send)
            val io = ProtocolHostIo(instance, 1, binding.attemptGeneration.value, handoff::send, handoff::release)
            val state = ProtocolHostSessionState(instance)
            val signer = ProtocolHostSignature(io, instance, instance) { bytes -> authority.sign(localKey, bytes) }
            val qr = ProtocolHostQrPairing(io, registration, binding.expectedPeer, fetch = { request ->
                if (binding.incoming) issuer.borrowMaterial(request.registrationId) else {
                    val wall = Instant.now().epochSecond
                    if (wall >= expiresAt) null else borrowScan(checkNotNull(presentation), wall)
                }
            }, consume = if (binding.incoming) { request ->
                issuer.consume(request) { use, expiry, wall ->
                    authority.consumeInvitation(ProtocolInvitationUse(use.registrationId, use.peer, use.attempt, use.bindingDigest, expiry), wall)
                }
            } else null)
            val flow = createAdmissionFlow(io, state, instance, qr)
            val native = ProtocolSession.create(config)
            val audioCommands = NativeAudioChannel(io, instance, usage.descriptor.id.value, binding.incoming)
            lateinit var active: NativeIntegrationSession
            val driver = ProtocolHostDriver(io, signer, native::tryPoll, { command, at -> native.drive(command, at, 32).status }, now,
                beforePoll = { state.maintainAuthority(io, now()) }, qrPairing = qr) { opcode, output, at ->
                when (opcode) {
                    3 -> flow.complete(output, at)
                    5, 8, 11, 12 -> active.observeChannel(opcode, output)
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
        qr: ProtocolHostQrPairing): ProtocolHostAdmissionFlow {
        return ProtocolHostAdmissionFlow(ProtocolHostAdmission(io, instance), state, evaluate = { request ->
            val revision = if (qr.matchesAdmission(request)) authority.evaluate(request.remotePeer.toProtocolPeerId()) else null
            if (revision == null || revision <= 0) null else ProtocolHostGrant(newId(), revision, -1, ByteArray(32))
        }, stage = { request ->
            val grant = checkNotNull(request.prepared)
            val confirm = authority.stage(ProtocolAdmissionEvidence(
                ProtocolHostPairingMaterial.hex(instance), ProtocolHostPairingMaterial.hex(request.logicalSession),
                localPeer, request.remotePeer.toProtocolPeerId(), request.identityAlgorithm,
                ProtocolHostPairingMaterial.hex(request.publicKey), ProtocolHostPairingMaterial.hex(request.bindingDigest),
                ProtocolHostPairingMaterial.hex(request.mechanismDigest), ProtocolHostPairingMaterial.hex(grant.authorization),
                grant.revision, grant.deadlineUs.toULong().toString(16).padStart(16, '0'),
                ProtocolHostPairingMaterial.hex(grant.permissionDigest),
            ))
            confirm?.let { commit -> { state.bindLongTermAuthority(commit()) } }
        })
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
