package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.getOrElse
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.selects.onTimeout
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.EOFException
import java.io.IOException
import java.util.UUID

internal class NativeIntegrationSession(
    private val native: ProtocolSession,
    private val io: ProtocolHostIo,
    private val driver: ProtocolHostDriver,
    private val state: ProtocolHostSessionState,
    private val handoff: ProtocolUsageHandoff,
    private val reader: ProtocolRecordReader,
    private val resources: IResourceScope,
    private val now: () -> Long,
    private val incoming: Boolean,
    private val audioCommands: NativeAudioChannel,
    private val unregister: (NativeIntegrationSession) -> Unit,
) : IProtocolSessionLease, IProtocolAuthorizationStatus, IProtocolLocalCapabilities, IProtocolCompanionSession {
    private val lifecycle = Mutex()
    private val operation = Mutex()
    private val commands = Mutex()
    private var capabilitiesRevision = 0L
    @Volatile private var localCapabilities: List<ProvidedService> = emptyList()
    @Volatile private var localCapabilitiesPublished = false
    @Volatile private var exactBinding: ProtocolSessionBinding? = null
    override val binding: ProtocolSessionBinding get() = checkNotNull(exactBinding)
    @Volatile private var failure: PluginFailure? = null
    @Volatile private var closing = false
    @Volatile private var closed = false
    private var prefetched: ByteArray? = null
    private var receiver: IOwnedWork? = null

    private val channelsByAlias = LinkedHashMap<Int, NativeAudioSendLease>()
    private val waitingChannels = ArrayList<NativeAudioSendLease>()
    private val pendingProposals = ArrayList<NativeAudioChannel.Proposal>()
    private var openingLease: NativeAudioSendLease? = null

    private val companionSendGate = Mutex()
    private val companionEvents = Channel<ProtocolCompanionEvent>(64)
    private val companionTxOwner = UUID.randomUUID()
    private val companionRxOwner = UUID.randomUUID()
    private var companionTx: NativeAudioSendLease? = null
    private var companionRx: NativeAudioSendLease? = null

    suspend fun authenticate(path: ByteArray, firstOffer: ByteArray?, cursor: RecordCursor) = operation.withLock {
        check(!closing)
        submit { path }
        firstOffer?.let { submit { io.receive(it) } }
        receive(cursor, provisional = true)
        prefetched = cursor.stop()
    }

    fun createHandoff(usage: IProtocolAdmissionUsage, owner: PluginInstanceId): ProtocolAdmissionHandoff =
        ProtocolAdmissionHandoff.fromNative(usage, owner, state, bind = { bound ->
            lifecycle.withLock {
                check(!closing && !closed)
                handoff.transfer(bound::send, bound::release)
                exactBinding = bound.binding
                receiver = resources.launch { monitor(bound) }
                this
            }
        }, close = ::close)

    private suspend fun monitor(bound: IProtocolConnectionUsage) {
        try {
            coroutineScope {
                val cursor = RecordCursor(reader, bound.receive(), this, provisional = false)
                try {
                    prefetched?.let { receiveRecord(it, provisional = false) }
                    prefetched = null
                    receive(cursor, provisional = false)
                } finally { cursor.stop() }
            }
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (error: Exception) {
            failure = PluginFailure(PluginFailureCode.Unavailable, "protocol-receive:" + error.javaClass.simpleName)
            companionEvents.close(error)
        }
    }

    private suspend fun receive(cursor: RecordCursor, provisional: Boolean) {
        val expected = if (provisional) ProtocolSessionPhase.Authenticating else ProtocolSessionPhase.Authenticated
        while (true) {
            currentCoroutineContext().ensureActive()
            submit { byteArrayOf() }
            val phase = state.phase
            if (provisional && phase == ProtocolSessionPhase.Authenticated) return
            if (phase != expected) throw IOException("Native session ended")
            val snapshot = native.snapshot
            val delayMs = if (snapshot.deadlineUs != -1L) ((snapshot.deadlineUs - now()) / 1000).coerceIn(1, 250) else 250
            val record = cursor.takeBefore(delayMs) ?: continue
            receiveRecord(record, provisional)
        }
    }

    private suspend fun receiveRecord(record: ByteArray, provisional: Boolean) {
        repeat(100) {
            val done = commands.withLock {
                check(!closing) { "Native session is closing" }
                val cmd = io.receive(record)
                val result = native.drive(cmd, now(), 32)
                when {
                    result.status == 4 && !provisional && state.phase == ProtocolSessionPhase.Authenticated -> {
                        drive(byteArrayOf())
                        true
                    }
                    result.status == 5 -> {
                        drive(byteArrayOf())
                        false
                    }
                    result.status != ProtocolSession.OK -> throw IOException("Native protocol status ${result.status}")
                    else -> {
                        driver.drain(64)
                        if (native.snapshot.workRemaining) drive(byteArrayOf())
                        true
                    }
                }
            }
            if (done) return
            delay(5)
        }
        throw IOException("Native protocol receive backpressure did not clear")
    }

    internal suspend fun submit(build: () -> ByteArray) {
        repeat(200) {
            val accepted = commands.withLock {
                check(!closing) { "Native session is closing" }
                drive(build(), yieldOnBackpressure = true)
            }
            if (accepted) return
            delay(5)
        }
        throw IOException("Native protocol command backpressure did not clear")
    }

    private suspend fun drive(input: ByteArray, yieldOnBackpressure: Boolean = false): Boolean {
        var command = input
        var flushedBackpressure = false
        repeat(64) {
            currentCoroutineContext().ensureActive()
            val result = native.drive(command, now(), 32)
            if (result.status != ProtocolSession.OK && result.status != 5) throw IOException("Native protocol status ${result.status}")
            val more = driver.drain(64)
            if (result.status == ProtocolSession.OK && !more && !native.snapshot.workRemaining) return true
            if (result.status == 5 && command.isNotEmpty()) {
                if (!flushedBackpressure) {
                    flushedBackpressure = true
                    val flush = native.drive(byteArrayOf(), now(), 32)
                    if (flush.status != ProtocolSession.OK && flush.status != 5)
                        throw IOException("Native protocol status ${flush.status}")
                    driver.drain(64)
                    return@repeat
                }
                if (yieldOnBackpressure) return false
            }
            if (result.status == ProtocolSession.OK) command = byteArrayOf()
        }
        throw IOException("Native protocol work could not be drained")
    }

    internal class RecordCursor(reader: ProtocolRecordReader, source: Flow<ByteArray>,
        scope: CoroutineScope, provisional: Boolean) {
        private val ready = Channel<ByteArray>(1)
        private val requestNext = Channel<Unit>(1)
        private var requested = false
        private val work = scope.launch {
            try {
                requestNext.receive()
                reader.read(source, endsConnection = !provisional).collect { bytes ->
                    check(ready.trySend(bytes).isSuccess)
                    requestNext.receive()
                }
                ready.close()
            } catch (cancelled: CancellationException) {
                ready.close(cancelled)
                throw cancelled
            } catch (error: Exception) { ready.close(error) }
        }

        private fun ensureRequested() {
            if (!requested) {
                requested = true
                check(requestNext.trySend(Unit).isSuccess)
            }
        }

        suspend fun take(): ByteArray {
            ensureRequested()
            return takeRecord(ready.receiveCatching())
        }

        suspend fun takeBefore(timeout: Long): ByteArray? {
            ensureRequested()
            return kotlinx.coroutines.selects.select {
                ready.onReceiveCatching { takeRecord(it) }
                @OptIn(ExperimentalCoroutinesApi::class)
                onTimeout(timeout) { null }
            }
        }

        private fun takeRecord(result: kotlinx.coroutines.channels.ChannelResult<ByteArray>): ByteArray {
            requested = false
            return result.getOrElse { throw it ?: EOFException("Physical protocol input ended") }
        }

        suspend fun stop(): ByteArray? = withContext(NonCancellable) {
            work.cancelAndJoin()
            ready.tryReceive().getOrNull()
        }
    }

    fun isCurrent(exact: ProtocolSessionBinding): Boolean =
        exactBinding == exact && getSnapshot().phase == ProtocolSessionPhase.Authenticated

    override fun getSnapshot(): ProtocolSessionSnapshot {
        val exact = binding
        val failed = failure
        val phase = when {
            closed -> ProtocolSessionPhase.Closed
            failed != null -> ProtocolSessionPhase.Failed
            closing -> ProtocolSessionPhase.Closing
            else -> state.phase
        }
        return ProtocolSessionSnapshot(exact, phase,
            if (phase == ProtocolSessionPhase.Authenticated) state.peerCapabilities() else emptyList(), failed)
    }

    override fun watch(): Flow<ProtocolSessionSnapshot> = flow {
        var previous: ProtocolSessionSnapshot? = null
        while (true) {
            val snapshot = getSnapshot()
            if (snapshot.phase != previous?.phase || snapshot.failure != previous?.failure ||
                snapshot.peerCapabilities != previous?.peerCapabilities) emit(snapshot)
            if (snapshot.phase in setOf(ProtocolSessionPhase.Closed, ProtocolSessionPhase.Failed, ProtocolSessionPhase.Revoked))
                break
            previous = snapshot
            delay(100)
        }
    }

    override fun getCurrentAuthorizationMode(binding: ProtocolSessionBinding): ProtocolAuthorizationMode? =
        if (isCurrent(binding)) state.authorizationMode() else null

    override suspend fun updateLocalCapabilities(capabilities: List<ProvidedService>) {
        val copy = capabilities.toList()
        repeat(200) {
            val accepted = commands.withLock {
                check(!closing && getSnapshot().phase == ProtocolSessionPhase.Authenticated) { "Session cannot publish capabilities" }
                val nextRevision = Math.addExact(capabilitiesRevision, 1L)
                val encoded = ProtocolHostCapabilities.encode(copy, nextRevision, incoming)
                if (drive(io.command(18, encoded), yieldOnBackpressure = true)) {
                    capabilitiesRevision = nextRevision
                    localCapabilities = copy
                    localCapabilitiesPublished = true
                    true
                } else false
            }
            if (accepted) return
            delay(5)
        }
        throw IOException("Native capability publication backpressure did not clear")
    }

    override fun receiveEvents(): Flow<ProtocolCompanionEvent> = flow {
        requireCompanionNegotiated()
        companionEvents.receiveAsFlow().collect { emit(it) }
    }

    override suspend fun sendRequest(request: ProtocolCompanionRequest) =
        sendCompanionPayload(ProtocolHostCompanionCodec.encodeRequest(binding, request))

    override suspend fun sendDecision(decision: ProtocolCompanionDecision) =
        sendCompanionPayload(ProtocolHostCompanionCodec.encodeDecision(binding, decision))

    private suspend fun sendCompanionPayload(payload: ByteArray) {
        requireCompanionNegotiated()
        companionSendGate.withLock {
            val lane = ensureCompanionTx()
            lane.send(payload)
        }
    }

    private fun requireCompanionNegotiated() {
        val snapshot = getSnapshot()
        if (snapshot.phase != ProtocolSessionPhase.Authenticated || !localCapabilitiesPublished ||
            snapshot.peerCapabilities.none {
                it.capabilityId.value == ProtocolHostCapabilities.COMPANION_SERVICE &&
                    it.contractVersion == ProtocolHostCapabilities.COMPANION_VERSION
            }) {
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_COMPANION_NEGOTIATION")
        }
    }

    private suspend fun ensureCompanionTx(): NativeAudioSendLease {
        companionTx?.takeIf { !it.closing && it.accepted }?.let { return it }
        var lease: NativeAudioSendLease? = null
        for (retry in 0 until 200) {
            val readyOrSubmitted = commands.withLock {
                requireCompanionNegotiated()
                val existing = companionTx?.takeIf { !it.closing }
                if (existing != null) {
                    lease = existing
                    true
                } else {
                    val created = NativeAudioSendLease(
                        this, BusinessInstanceId(companionTxOwner), ExecutionGeneration.from(1),
                        ChannelId.parse("companion/control"), ChannelFlowDirection.SendOnly,
                        ProtocolHostCapabilities.COMPANION_SERVICE, ProtocolHostCapabilities.COMPANION_VERSION,
                        ProtocolHostCapabilities.COMPANION_PURPOSE, audioCommands.sendMask, isCompanion = true,
                    )
                    companionTx = created
                    openingLease = created
                    try {
                        val accepted = withContext(NonCancellable) {
                            drive(audioCommands.open(companionTxOwner,
                                ProtocolHostCapabilities.COMPANION_SERVICE, ProtocolHostCapabilities.COMPANION_VERSION,
                                ProtocolHostCapabilities.COMPANION_PURPOSE, audioCommands.sendMask),
                                yieldOnBackpressure = true)
                        }
                        if (accepted) {
                            lease = created
                            true
                        } else {
                            if (openingLease === created) openingLease = null
                            if (companionTx === created) companionTx = null
                            false
                        }
                    } catch (error: Throwable) {
                        if (openingLease === created) openingLease = null
                        if (companionTx === created) companionTx = null
                        if (created.alias != 0) channelsByAlias.remove(created.alias)
                        throw error
                    }
                }
            }
            if (readyOrSubmitted) break
            delay(5)
        }
        val active = checkNotNull(lease) { "Native companion Channel open backpressure did not clear" }
        withTimeout(30_000) { active.ready.await() }
        return active
    }

    override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease {
        var created: NativeAudioSendLease? = null
        try {
            for (retry in 0 until 200) {
                val submitted = commands.withLock {
                    check(!closing && isCurrent(binding) &&
                        (request.scope as? BusinessScope.PeerScope)?.peerId == binding.expectedPeer &&
                        owner.value != UUID(0, 0) && request.id.value != UUID(0, 0)) {
                        "Channel has no current authorization"
                    }
                    val spec = ProtocolHostCapabilities.resolveWireChannel(
                        purpose, channel, direction, incoming, localCapabilities, state.peerCapabilities())
                    check(!hasConflictingChannel(channel, request.id)) { "Business Channel is already bound" }
                    val instance = created ?: NativeAudioSendLease(
                        this, request.id, request.generation, channel, direction,
                        spec.service, spec.version, spec.purpose, spec.directions, isCompanion = false,
                    ).also { created = it }
                    if (spec.proposes) {
                        openingLease = instance
                        try {
                            val accepted = withContext(NonCancellable) {
                                drive(audioCommands.open(request.id.value, spec.service, spec.version, spec.purpose, spec.directions),
                                    yieldOnBackpressure = true)
                            }
                            if (!accepted) {
                                if (openingLease === instance) openingLease = null
                                false
                            } else true
                        } catch (error: Throwable) {
                            if (openingLease === instance) openingLease = null
                            if (instance.alias != 0) channelsByAlias.remove(instance.alias)
                            throw error
                        }
                    } else {
                        val matched = tryTakePendingProposal(spec.service, spec.version, spec.purpose, spec.directions)
                        if (matched != null) {
                            instance.alias = matched.alias
                            channelsByAlias[matched.alias] = instance
                            try {
                                val accepted = withContext(NonCancellable) {
                                    drive(audioCommands.decide(matched, instance.ownerId.value, spec.directions),
                                        yieldOnBackpressure = true)
                                }
                                if (!accepted) {
                                    channelsByAlias.remove(matched.alias)
                                    instance.alias = 0
                                    pendingProposals.add(0, matched)
                                    false
                                } else true
                            } catch (error: Throwable) {
                                channelsByAlias.remove(matched.alias)
                                throw error
                            }
                        } else {
                            waitingChannels.add(instance)
                            true
                        }
                    }
                }
                if (submitted) break
                delay(5)
            }
            val lease = checkNotNull(created)
            check(lease.alias != 0 || lease in waitingChannels || lease.ready.isCompleted) {
                "Native Channel open backpressure did not clear"
            }
            withTimeout(30_000) { lease.ready.await() }
            return lease
        } catch (error: Throwable) {
            created?.let { try { it.release() } catch (cleanup: Exception) { error.addSuppressed(cleanup) } }
            throw error
        }
    }

    private fun hasConflictingChannel(channel: ChannelId, ownerId: BusinessInstanceId): Boolean =
        waitingChannels.any { !it.closing && (it.channelId == channel || (it.ownerId == ownerId && it.channelId == channel)) } ||
            channelsByAlias.values.any { !it.isCompanion && !it.closing && it.channelId == channel }

    private fun tryTakePendingProposal(service: String, version: String, purpose: String, directions: Byte): NativeAudioChannel.Proposal? {
        val index = pendingProposals.indexOfFirst {
            it.service == service && it.version == version && it.purpose == purpose && it.directions == directions
        }
        return if (index >= 0) pendingProposals.removeAt(index) else null
    }

    private fun canBufferProposal(proposal: NativeAudioChannel.Proposal): Boolean {
        val bound = exactBinding ?: return false
        if (!proposal.valid || closing || pendingProposals.size >= 16 || !isCurrent(bound)) return false
        if (proposal.service == ProtocolHostCapabilities.AUDIO_SERVICE) {
            return proposal.version == ProtocolHostCapabilities.AUDIO_VERSION &&
                proposal.purpose == "audio.primary" &&
                proposal.directions == audioCommands.receiveMask &&
                localCapabilities.any {
                    it.capabilityId.value == ProtocolHostCapabilities.AUDIO_RECEIVE &&
                        it.contractVersion == ProtocolHostCapabilities.AUDIO_VERSION
                }
        }
        return localCapabilities.any { it.capabilityId.value == proposal.service && it.contractVersion == proposal.version }
    }

    private fun requireActiveChannel(lease: NativeAudioSendLease) {
        check(!closing && !lease.closing && lease.accepted && lease.alias != 0 &&
            channelsByAlias[lease.alias] === lease && isCurrent(binding)) {
            "Channel has closed"
        }
    }

    suspend fun sendChannel(lease: NativeAudioSendLease, payload: ByteArray): Boolean = commands.withLock {
        requireActiveChannel(lease)
        drive(audioCommands.send(lease.alias, lease.ownerId.value, payload), yieldOnBackpressure = true)
    }

    suspend fun updateChannelProperties(lease: NativeAudioSendLease, properties: ChannelProperties) = submit {
        requireActiveChannel(lease)
        audioCommands.update(lease.alias, lease.ownerId.value, properties)
    }

    suspend fun receiveChannelMessage(lease: NativeAudioSendLease, delivery: ProtocolHostMessage.Delivery) {
        repeat(200) {
            val released = commands.withLock {
                if (closing || lease.closing || channelsByAlias[lease.alias] !== lease)
                    throw IOException("Channel has closed")
                val receipt = releaseChannelMessage(lease, delivery)
                if (drive(receipt.command, yieldOnBackpressure = true)) {
                    receipt.accepted?.invoke()
                    true
                } else false
            }
            if (released) return
            delay(5)
        }
        throw IOException("Native Channel message release backpressure did not clear")
    }

    suspend fun releaseChannel(lease: NativeAudioSendLease) {
        var waitClose = false
        for (retry in 0 until 200) {
            val done = commands.withLock {
                lease.closing = true
                lease.messages.close()
                lease.properties.close()
                waitingChannels.remove(lease)
                if (openingLease === lease) openingLease = null
                if (closing || failure != null || lease.alias == 0 || channelsByAlias[lease.alias] !== lease) {
                    removeChannelReference(lease)
                    return
                }
                waitClose = true
                if (lease.closed.isCompleted || lease.remoteClosing || !lease.accepted) {
                    drive(byteArrayOf())
                    true
                } else {
                    try {
                        drive(audioCommands.close(lease.alias, lease.ownerId.value), yieldOnBackpressure = true)
                    } catch (error: IOException) {
                        if (error.message == "Native protocol status 4") {
                            drive(byteArrayOf())
                            true
                        } else throw error
                    }
                }
            }
            if (done) break
            delay(5)
        }
        if (waitClose) withTimeout(30_000) { lease.closed.await() }
    }

    fun releaseClosingChannelMessage(): ProtocolHostReceipt? {
        for (lease in channelsByAlias.values) {
            if (!lease.closing || lease.deliveries.isEmpty()) continue
            val delivery = lease.deliveries.values.first()
            return releaseChannelMessage(lease, delivery)
        }
        return null
    }

    private fun releaseChannelMessage(lease: NativeAudioSendLease, delivery: ProtocolHostMessage.Delivery): ProtocolHostReceipt =
        ProtocolHostReceipt(delivery.owner.release(delivery)) {
            lease.deliveries.remove(delivery.lease)
            if (lease.closed.isCompleted && lease.deliveries.isEmpty())
                removeChannelReference(lease)
        }

    private fun removeChannelReference(lease: NativeAudioSendLease) {
        if (lease.alias != 0 && channelsByAlias[lease.alias] === lease)
            channelsByAlias.remove(lease.alias)
        if (companionTx === lease) companionTx = null
        if (companionRx === lease) companionRx = null
    }

    private fun failChannel(lease: NativeAudioSendLease, error: Throwable) {
        lease.closing = true
        lease.messages.close()
        lease.properties.close()
        lease.ready.completeExceptionally(error)
        lease.closed.completeExceptionally(error)
        if (lease.deliveries.isEmpty()) removeChannelReference(lease)
    }

    fun observeChannel(opcode: Int, output: ByteArray): ProtocolHostReceipt? {
        when (opcode) {
            5 -> {
                val proposal = audioCommands.readProposal(output)
                val bound = exactBinding
                if (!proposal.valid || bound == null || !isCurrent(bound))
                    return ProtocolHostReceipt(audioCommands.decide(proposal, null))

                if (proposal.service == ProtocolHostCapabilities.COMPANION_SERVICE &&
                    proposal.version == ProtocolHostCapabilities.COMPANION_VERSION &&
                    proposal.purpose == ProtocolHostCapabilities.COMPANION_PURPOSE &&
                    proposal.directions == audioCommands.receiveMask &&
                    localCapabilitiesPublished && companionRx == null) {
                    val rx = NativeAudioSendLease(
                        this, BusinessInstanceId(companionRxOwner), ExecutionGeneration.from(1),
                        ChannelId.parse("companion/control"), ChannelFlowDirection.ReceiveOnly,
                        proposal.service, proposal.version, proposal.purpose, proposal.directions, isCompanion = true,
                    ).apply { alias = proposal.alias }
                    companionRx = rx
                    channelsByAlias[proposal.alias] = rx
                    return ProtocolHostReceipt(audioCommands.decide(proposal, companionRxOwner, proposal.directions))
                }

                val waitingIndex = waitingChannels.indexOfFirst {
                    !it.closing && it.alias == 0 &&
                        it.wireService == proposal.service && it.wireVersion == proposal.version &&
                        it.wirePurpose == proposal.purpose && it.wireDirections == proposal.directions
                }
                if (waitingIndex >= 0) {
                    val waiting = waitingChannels.removeAt(waitingIndex)
                    waiting.alias = proposal.alias
                    channelsByAlias[proposal.alias] = waiting
                    return ProtocolHostReceipt(audioCommands.decide(proposal, waiting.ownerId.value, waiting.wireDirections))
                }

                if (canBufferProposal(proposal)) {
                    pendingProposals.add(proposal)
                    return null
                }
                return ProtocolHostReceipt(audioCommands.decide(proposal, null))
            }
            6 -> {
                val body = audioCommands.read(6, output)
                if (body.remaining() < 12) throw IOException("Truncated native Channel message")
                val alias = body.getInt(8)
                val lease = channelsByAlias[alias] ?: throw IOException("Unowned native Channel message")
                val owner = lease.messageOwner ?: audioCommands.messageOwner(lease.alias, lease.ownerId.value).also { lease.messageOwner = it }
                val delivery = owner.read(output)
                if (lease.closing) return ProtocolHostReceipt(owner.release(delivery))

                if (lease.isCompanion) {
                    val decoded = ProtocolHostCompanionCodec.decode(binding, delivery.message.payload)
                    if (!companionEvents.trySend(decoded).isSuccess)
                        throw IOException("Native companion event budget exceeded")
                    return ProtocolHostReceipt(owner.release(delivery))
                }

                lease.deliveries[delivery.lease] = delivery
                if (!lease.messages.trySend(delivery).isSuccess)
                    throw IOException("Native Channel message budget exceeded")
            }
            8 -> {
                val (alias, phase, reason) = audioCommands.phase(output)
                val opening = openingLease
                if (phase == 1 && opening != null && opening.alias == 0) {
                    opening.alias = alias
                    channelsByAlias[alias] = opening
                    openingLease = null
                    return null
                }
                val lease = channelsByAlias[alias] ?: return null
                when (phase) {
                    3 -> {
                        lease.accepted = true
                        if (lease.closing) return ProtocolHostReceipt(audioCommands.close(alias, lease.ownerId.value))
                        lease.ready.complete(Unit)
                    }
                    4, 5, 6 -> {
                        lease.closing = true
                        lease.remoteClosing = true
                        lease.messages.close()
                        lease.properties.close()
                        lease.ready.completeExceptionally(IOException("Native Channel ended with reason $reason"))
                        if (phase == 4 || phase == 6) {
                            lease.closed.complete(Unit)
                            if (lease.deliveries.isEmpty()) removeChannelReference(lease)
                        }
                    }
                }
            }
            10 -> {
                val (scope, id, reason) = audioCommands.notice(output)
                if (scope == 2) {
                    val error = IOException("Native Channel failed with reason $reason")
                    val opening = openingLease
                    if (opening != null && (opening.alias == 0 || (opening.alias.toLong() and 0xffffffffL) == id)) {
                        openingLease = null
                        failChannel(opening, error)
                    } else {
                        val failed = channelsByAlias[id.toInt()]
                        if (failed != null && (failed.alias.toLong() and 0xffffffffL) == id)
                            failChannel(failed, error)
                    }
                }
            }
            11 -> {
                val (alias, revision, snapshot) = audioCommands.properties(output)
                val lease = channelsByAlias[alias]
                if (lease != null && !lease.closing) {
                    check(java.lang.Long.compareUnsigned(revision, lease.revision) > 0) { "Stale Channel properties" }
                    lease.revision = revision
                    lease.properties.trySend(snapshot)
                }
            }
            12 -> audioCommands.read(12, output)
        }
        return null
    }

    override suspend fun close() = withContext(NonCancellable) {
        lifecycle.withLock {
            if (closed) return@withLock
            closing = true
            companionEvents.close()
            receiver?.let { owned ->
                owned.requestCancel()
                try { owned.awaitCompletion() } catch (_: CancellationException) { }
            }
            operation.withLock {
                commands.withLock {
                    openingLease?.let { opening ->
                        openingLease = null
                        opening.closing = true
                        opening.ready.cancel()
                        opening.closed.complete(Unit)
                    }
                    for (waiting in waitingChannels) {
                        waiting.closing = true
                        waiting.messages.close()
                        waiting.properties.close()
                        waiting.ready.cancel()
                        waiting.closed.complete(Unit)
                    }
                    waitingChannels.clear()
                    for (lease in channelsByAlias.values) {
                        lease.closing = true
                        lease.messages.close()
                        lease.properties.close()
                        lease.ready.cancel()
                    }
                    if (pendingProposals.isNotEmpty()) {
                        val copy = pendingProposals.toList()
                        pendingProposals.clear()
                        for (proposal in copy) drive(audioCommands.decide(proposal, null))
                    }
                    stopNative()
                    for (lease in channelsByAlias.values) lease.closed.complete(Unit)
                    channelsByAlias.clear()
                    companionTx = null
                    companionRx = null
                }
            }
        }
    }

    private suspend fun stopNative() {
        driver.requestStop {
            val result = native.stop(now())
            if (result.status != ProtocolSession.OK && result.status != ProtocolSession.BUSY)
                throw IOException("Native protocol status ${result.status}")
        }
        repeat(64) {
            driver.drain(64)
            releaseClosingChannelMessage()?.let { release ->
                drive(release.command)
                release.accepted?.invoke()
                return@repeat
            }
            if (native.snapshot.phase == 10) {
                native.close()
                driver.close()
                closed = true
                unregister(this)
                return
            }
            val result = native.drive(byteArrayOf(), now(), 32)
            if (result.status != ProtocolSession.OK && result.status != 5)
                throw IOException("Native protocol status ${result.status}")
        }
        throw IOException("Native Session cleanup did not converge")
    }
}
