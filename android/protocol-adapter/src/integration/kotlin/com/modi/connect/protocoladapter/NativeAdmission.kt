package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.plugins.PluginInstanceId
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.time.Instant
import java.util.Base64
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

internal class NativeAdmission(
    private val localPeer: PeerId,
    private val authority: IProtocolAdmissionAuthority,
    private val issuer: ProtocolInvitationIssuer,
    private val resources: IResourceScope,
    private val now: () -> Long,
    private val wallClock: () -> Instant = Instant::now,
    private val transportProviders: () -> List<com.modi.connect.core.transports.TransportProviderDescriptor> = ::emptyList,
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
        try { admitOwned(binding, usage, owner, this, attempt) }
        finally { synchronized(gate) { attempts.remove(attempt) } }
    }

    private suspend fun admitOwned(
        binding: ProtocolAdmissionBinding,
        usage: IProtocolAdmissionUsage,
        owner: PluginInstanceId,
        scope: kotlinx.coroutines.CoroutineScope,
        attemptJob: Job,
    ): IProtocolAdmissionLease {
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
        var sasPromptId: UUID? = null
        try {
            val firstOffer = if (binding.incoming) cursor.take() else null
            val entry: Byte
            val mode: Byte
            val modeEnum: ProtocolAuthorizationMode
            val logical: ByteArray
            val pin: ByteArray
            val expected: ByteArray?
            val sessionGrant: ByteArray
            val grantVersion: Long
            var registration: String? = null
            var expiresAt = 0L
            var recovery: ProtocolConfirmedAdmission? = null
            var pakeVerifierBinding: ProtocolPakeVerifierBinding? = null
            var pakeProverUsage: IProtocolPakeAdmissionUsage? = null
            var pakeProverParams: ByteArray? = null

            if (firstOffer != null) {
                val offer = ProtocolSession.inspectIncomingOffer(firstOffer)
                require(offer.status == ProtocolSession.OK && offer.mode in 1..2) {
                    "A live local pairing offer or confirmed authorization is required"
                }
                mode = offer.mode.toByte()
                modeEnum = if (offer.mode == 2) ProtocolAuthorizationMode.Temporary else ProtocolAuthorizationMode.LongTerm
                when (offer.entry) {
                    1 -> {
                        entry = 1
                        logical = offer.logicalSession()
                        pin = offer.invitation()
                        val invitationHex = ProtocolHostPairingMaterial.hex(pin)
                        registration = invitationHex
                        checkNotNull(issuer.borrowMaterial(invitationHex, mode)) {
                            "Invitation is no longer available or mode does not match"
                        }.fill(0)
                        expected = binding.expectedPeer?.let(::decodePeer)
                        sessionGrant = newId()
                        grantVersion = 1
                    }
                    2 -> {
                        require(offer.invitation().all { it == 0.toByte() }) { "SAS offer cannot carry an invitation identifier" }
                        entry = 2
                        logical = offer.logicalSession()
                        pin = ByteArray(0)
                        expected = binding.expectedPeer?.let(::decodePeer)
                        sessionGrant = newId()
                        grantVersion = 1
                    }
                    3 -> {
                        pin = offer.invitation()
                        require(pin.size == 16 && pin.any { it != 0.toByte() }) { "PAKE offer requires a valid registration identifier" }
                        registration = ProtocolHostPairingMaterial.hex(pin)
                        val resolvedVerifier = checkNotNull(authority.resolvePakeVerifier(registration, modeEnum)) {
                            "No active PAKE verification window matches the incoming registration and mode"
                        }
                        require(resolvedVerifier.allowedMode == modeEnum) { "PAKE authorization mode mismatch" }
                        pakeVerifierBinding = resolvedVerifier
                        entry = 3
                        logical = offer.logicalSession()
                        expected = binding.expectedPeer?.let(::decodePeer)
                        sessionGrant = newId()
                        grantVersion = 1
                    }
                    4 -> {
                        require(offer.invitation().all { it == 0.toByte() }) { "Authorized recovery cannot carry an invitation" }
                        logical = offer.logicalSession()
                        val logicalHex = ProtocolHostPairingMaterial.hex(logical)
                        val resolved = checkNotNull(authority.resolveReconnect(binding.expectedPeer, logicalHex, modeEnum)) {
                            "No confirmed authorization for incoming recovery"
                        }
                        require(resolved.mode == modeEnum) { "Authorized recovery mode mismatch" }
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
                val sasMode = (usage as? IProtocolSasAdmissionUsage)?.getSasAuthorizationMode()
                val pakeMode = (usage as? IProtocolPakeAdmissionUsage)?.getPakeAuthorizationMode()
                if (scan != null) {
                    presentation = scan
                    val wall = wallClock()
                    val target = ApprovedProtocolMetadata.previewInvitation(scan, wall)
                    require(target.expectedPeer == binding.expectedPeer && target.endpoints.any { it.provider == usage.descriptor.id }) {
                        "Invitation does not match the confirmed target"
                    }
                    val preview = ProtocolSession.inspectInvitationPresentation(scan, wall.epochSecond, 600)
                    require(preview.mode in 1..2) { "Unsupported invitation authorization mode" }
                    entry = 1
                    mode = preview.mode.toByte()
                    modeEnum = if (preview.mode == 2) ProtocolAuthorizationMode.Temporary else ProtocolAuthorizationMode.LongTerm
                    expiresAt = preview.expiresUnixSeconds
                    logical = newId()
                    pin = preview.invitationId() + preview.identityKey()
                    registration = ProtocolHostPairingMaterial.hex(preview.invitationId())
                    expected = binding.expectedPeer?.let(::decodePeer)
                    sessionGrant = newId()
                    grantVersion = 1
                } else if (sasMode != null) {
                    entry = 2
                    modeEnum = sasMode
                    mode = if (sasMode == ProtocolAuthorizationMode.Temporary) 2 else 1
                    logical = newId()
                    pin = ByteArray(0)
                    expected = binding.expectedPeer?.let(::decodePeer)
                    sessionGrant = newId()
                    grantVersion = 1
                } else if (pakeMode != null && usage is IProtocolPakeAdmissionUsage) {
                    val rawParams = usage.getPakeParameters()
                    require(rawParams != null && rawParams.size in 46..301 && rawParams.copyOfRange(0, 16).any { it != 0.toByte() }) {
                        "Invalid PAKE prover parameters"
                    }
                    pakeProverUsage = usage
                    pakeProverParams = rawParams.copyOf()
                    entry = 3
                    modeEnum = pakeMode
                    mode = if (pakeMode == ProtocolAuthorizationMode.Temporary) 2 else 1
                    logical = newId()
                    pin = pakeProverParams.copyOfRange(0, 16)
                    registration = ProtocolHostPairingMaterial.hex(pin)
                    expected = binding.expectedPeer?.let(::decodePeer)
                    sessionGrant = newId()
                    grantVersion = 1
                } else {
                    val targetPeer = checkNotNull(binding.expectedPeer) { "The selected target requires a confirmed invitation" }
                    val resolved = checkNotNull(authority.resolveReconnect(targetPeer, null, null)) {
                        "The selected target has no confirmed durable authorization"
                    }
                    validateConfirmedAdmission(resolved, binding.localPeer, targetPeer, null)
                    recovery = resolved
                    entry = 4
                    modeEnum = resolved.mode
                    mode = if (modeEnum == ProtocolAuthorizationMode.Temporary) 2 else 1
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
            val ioGen = binding.attemptGeneration.value
            val config = ProtocolHostSessionConfiguration.encode(binding.incoming, entry, mode,
                decodePeer(binding.localPeer), expected, logical, instance,
                instance, localKey, pin, sessionGrant, newId(), grantVersion)
            val handoff = ProtocolUsageHandoff(usage::send)
            val io = ProtocolHostIo(instance, 1, ioGen, handoff::send, handoff::release)
            val state = ProtocolHostSessionState(instance)
            val signer = ProtocolHostSignature(io, instance, instance) { bytes -> authority.sign(localKey, bytes) }
            val qr = if (entry.toInt() == 1) ProtocolHostQrPairing(io, checkNotNull(registration), binding.expectedPeer, fetch = { request ->
                if (binding.incoming) issuer.borrowMaterial(request.registrationId, mode) else {
                    val wall = wallClock().epochSecond
                    if (wall >= expiresAt) null else borrowScan(checkNotNull(presentation), wall)
                }
            }, consume = if (binding.incoming) { request ->
                issuer.consume(request) { use, expiry, wall ->
                    authority.consumeInvitation(ProtocolInvitationUse(use.registrationId, use.peer, use.attempt, use.bindingDigest, expiry, modeEnum), wall)
                }
            } else null, expectedMode = mode.toInt()) else null

            val pakeVerifier = if (entry.toInt() == 3 && binding.incoming && pakeVerifierBinding != null) {
                ProtocolHostPakeVerifier(io, pakeVerifierBinding.copyParameters()) { request, digest, use ->
                    (binding.expectedPeer == null || request.peer == binding.expectedPeer) &&
                        pakeVerifierBinding.tryBorrowVerifier(
                            ProtocolPakeUse(request.peer, request.registrationId, request.attempt, request.bindingDigest),
                            digest,
                            use,
                        )
                }
            } else null

            val confirmation = if (entry.toInt() == 2) ProtocolHostConfirmation(io) else null
            var sasRequest: ProtocolHostConfirmation.Request? = null
            val sasResponded = AtomicBoolean(false)
            val sasLocallyAccepted = AtomicBoolean(false)

            val flow = createAdmissionFlow(io, state, instance, entry.toInt(), mode.toInt(), modeEnum, qr, recovery) {
                if (sasLocallyAccepted.get()) sasRequest?.peer else null
            }
            val native = ProtocolSession.create(config)
            val audioCommands = NativeAudioChannel(io, instance, usage.descriptor.id.value, binding.incoming)
            lateinit var active: NativeIntegrationSession
            val driver = ProtocolHostDriver(
                io = io,
                signer = signer,
                poll = native::tryPoll,
                submit = { command, at -> native.drive(command, at, 32).status },
                now = now,
                resolveUsage = { alias, gen -> active.resolveUsage(alias, gen) },
                beforePoll = { state.maintainAuthority(io, now()) ?: active.releaseClosingChannelMessage() },
                qrPairing = qr,
                pakeVerifier = pakeVerifier,
            ) { opcode, output, at ->
                when {
                    opcode == 3 -> flow.complete(output, at)
                    opcode == 4 -> {
                        check(confirmation != null && sasRequest == null) { "Unexpected native SAS confirmation request" }
                        val req = confirmation.read(output)
                        if ((binding.expectedPeer != null && req.peer != binding.expectedPeer) ||
                            authority.evaluate(req.peer, entry.toInt(), modeEnum) == null
                        ) {
                            ProtocolHostReceipt(confirmation.respond(req, false, at))
                        } else {
                            sasRequest = req
                            val promptId = UUID.randomUUID()
                            sasPromptId = promptId
                            authority.registerSasPrompt(
                                ProtocolSasConfirmationProposal(
                                    promptId = promptId,
                                    verifiedPeer = req.peer,
                                    digits = req.digits,
                                    mode = modeEnum,
                                    incoming = binding.incoming,
                                    respond = { accepted ->
                                        if (!sasResponded.compareAndSet(false, true)) false
                                        else {
                                            authority.removeSasPrompt(promptId)
                                            if (!accepted) {
                                                try { active.submitControl { confirmation.respond(req, false, now()) } } catch (_: Throwable) {}
                                                attemptJob.cancel("SAS rejected by local user")
                                                true
                                            } else {
                                                sasLocallyAccepted.set(true)
                                                active.submitControl { confirmation.respond(req, true, now()) }
                                                true
                                            }
                                        }
                                    },
                                ),
                            )
                            null
                        }
                    }
                    opcode == 14 && entry.toInt() == 3 && !binding.incoming && pakeProverUsage != null && pakeProverParams != null -> {
                        val isSetup = ProtocolHostPairingMaterial.matches(output, 3, 1)
                        val req = ProtocolHostPairingMaterial.read(io, output, 3, if (isSetup) 1 else 2)
                        if (req.registrationId != registration ||
                            (binding.expectedPeer != null && req.peer != binding.expectedPeer)
                        ) {
                            ProtocolHostReceipt(ProtocolHostPairingMaterial.reply(io, req.operation, 3, byteArrayOf()))
                        } else if (isSetup) {
                            val setupMaterial = ByteBuffer.allocate(5 + pakeProverParams.size).order(ByteOrder.LITTLE_ENDIAN)
                                .put(1)
                                .putShort(pakeProverParams.size.toShort())
                                .put(pakeProverParams)
                                .putShort(0)
                                .array()
                            ProtocolHostReceipt(
                                ProtocolHostPairingMaterial.reply(io, req.operation, 3, setupMaterial),
                                sensitive = true,
                            )
                        } else {
                            val prepared = pakeProverUsage.usePakeSecret { secret ->
                                native.preparePake(req.operation, secret) == ProtocolSession.OK
                            }
                            ProtocolHostReceipt(
                                ProtocolHostPairingMaterial.reply(io, req.operation, 3, byteArrayOf(if (prepared) 1 else 0)),
                            )
                        }
                    }
                    opcode in setOf(5, 6, 8, 11, 12) -> active.observeChannel(opcode, output)
                    opcode == 10 -> {
                        state.observe(output, at)
                        active.observeChannel(opcode, output)
                    }
                    else -> {
                        state.observe(output, at)
                        null
                    }
                }
            }
            active = NativeIntegrationSession(
                native, io, driver, state, handoff, reader, resources, now, binding.incoming,
                audioCommands, ::unregister, owner, instance, ioGen,
                usage.descriptor.id.value, transportProviders,
            )
            session = active
            register(active)
            val path = io.addPath(instance, binding.connectionId.value, usage.descriptor, byteArrayOf(1), pathGrant, 1)
            try {
                active.authenticate(path, firstOffer, cursor)
                currentCoroutineContext().ensureActive()
            } catch (authError: Throwable) {
                val pendingSas = sasRequest
                if (confirmation != null && pendingSas != null && sasResponded.compareAndSet(false, true)) {
                    withContext(NonCancellable) {
                        runCatching { active.submitControl { confirmation.respond(pendingSas, false, now()) } }
                    }
                }
                throw authError
            }
            return active.createHandoff(usage, owner)
        } catch (error: Throwable) {
            try { cursor.stop() } catch (cleanup: Throwable) { error.addSuppressed(cleanup) }
            try { session?.close() } catch (cleanup: Throwable) { error.addSuppressed(cleanup) }
            throw error
        } finally {
            presentation = null
            sasPromptId?.let(authority::removeSasPrompt)
        }
    }

    private fun createAdmissionFlow(
        io: ProtocolHostIo,
        state: ProtocolHostSessionState,
        instance: ByteArray,
        expectedEntry: Int,
        expectedMode: Int,
        expectedModeEnum: ProtocolAuthorizationMode,
        qr: ProtocolHostQrPairing?,
        recovery: ProtocolConfirmedAdmission?,
        confirmedSasPeer: () -> PeerId?,
    ): ProtocolHostAdmissionFlow {
        return ProtocolHostAdmissionFlow(
            admission = ProtocolHostAdmission(io, instance),
            state = state,
            evaluate = { request ->
                if (request.entry != expectedEntry || request.mode != expectedMode || request.identityAlgorithm != 1) {
                    null
                } else if (recovery != null) {
                    val remote = request.remotePeer.toProtocolPeerId()
                    val allowed = if (expectedModeEnum == ProtocolAuthorizationMode.LongTerm) {
                        authority.stageReconnect(recovery) != null
                    } else {
                        authority.evaluate(remote, 4, ProtocolAuthorizationMode.Temporary) != null
                    }
                    if (qr != null || request.entry != 4 || !allowed ||
                        ProtocolHostPairingMaterial.hex(request.logicalSession) != recovery.logicalSession ||
                        remote != recovery.verifiedPeer ||
                        ProtocolHostPairingMaterial.hex(request.publicKey) != recovery.publicKey
                    ) null
                    else ProtocolHostGrant(
                        decodeHex(recovery.authorization, 16),
                        recovery.revision,
                        java.lang.Long.parseUnsignedLong(recovery.deadline, 16),
                        decodeHex(recovery.permissionDigest, 32, allowZero = true),
                    )
                } else {
                    val remote = request.remotePeer.toProtocolPeerId()
                    val mechanismOk = when (request.entry) {
                        1 -> qr?.matchesAdmission(request) == true
                        2 -> confirmedSasPeer() == remote
                        3 -> true
                        else -> false
                    }
                    val revision = if (mechanismOk) authority.evaluate(remote, request.entry, expectedModeEnum) else null
                    if (revision == null || revision <= 0) null else ProtocolHostGrant(newId(), revision, -1L, ByteArray(32))
                }
            },
            stage = { request ->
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
                    val confirm = authority.stage(buildEvidence(instance, request, grant), request.entry)
                    confirm?.let { commit -> { state.bindLongTermAuthority(commit()) } }
                }
            },
            stageTemporary = { request ->
                val grant = checkNotNull(request.prepared)
                if (recovery != null) {
                    if (qr != null || request.entry != 4 || request.mode != 2 || request.identityAlgorithm != 1 ||
                        ProtocolHostPairingMaterial.hex(request.logicalSession) != recovery.logicalSession ||
                        ProtocolHostPairingMaterial.hex(request.remotePeer) != recovery.verifiedPeer.value ||
                        ProtocolHostPairingMaterial.hex(request.publicKey) != recovery.publicKey ||
                        ProtocolHostPairingMaterial.hex(grant.authorization) != recovery.authorization ||
                        grant.revision != recovery.revision ||
                        ProtocolHostPairingMaterial.hex(grant.permissionDigest) != recovery.permissionDigest
                    ) null
                    else authority.stageTemporaryReconnect(recovery, now, state::bindTemporaryLifetime)
                } else {
                    authority.stageTemporary(buildEvidence(instance, request, grant), request.entry, state::bindTemporaryLifetime)
                }
            },
        )
    }

    private fun buildEvidence(
        instance: ByteArray,
        request: ProtocolHostAdmission.Request,
        grant: ProtocolHostGrant,
    ) = ProtocolAdmissionEvidence(
        ProtocolHostPairingMaterial.hex(instance),
        ProtocolHostPairingMaterial.hex(request.logicalSession),
        localPeer,
        request.remotePeer.toProtocolPeerId(),
        request.identityAlgorithm,
        ProtocolHostPairingMaterial.hex(request.publicKey),
        ProtocolHostPairingMaterial.hex(request.bindingDigest),
        ProtocolHostPairingMaterial.hex(request.mechanismDigest),
        ProtocolHostPairingMaterial.hex(grant.authorization),
        grant.revision,
        grant.deadlineUs.toULong().toString(16).padStart(16, '0'),
        ProtocolHostPairingMaterial.hex(grant.permissionDigest),
    )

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
