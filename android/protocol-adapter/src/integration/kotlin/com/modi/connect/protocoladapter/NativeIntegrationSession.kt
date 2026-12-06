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
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.security.SecureRandom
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
    private val ownerId: PluginInstanceId? = null,
    nativeInstance: ByteArray = ByteArray(16),
    private val initialIoGeneration: Long = 1L,
    private val primaryProvider: String = "",
    private val transportProviders: () -> List<com.modi.connect.core.transports.TransportProviderDescriptor> = ::emptyList,
) : IProtocolSessionLease, IProtocolAuthorizationStatus, IProtocolLocalCapabilities, IProtocolCompanionSession, IProtocolSessionMultiPathControl {
    private class AttachedPath(
        val alias: Int,
        val usageId: ByteArray,
        val ioGeneration: Long,
        val connectionId: ConnectionId,
        val providerId: TransportProviderId,
        val connectionGeneration: ExecutionGeneration,
        val io: ProtocolHostIo,
        val releaseUsage: suspend () -> Unit,
    ) {
        var readerWork: IOwnedWork? = null
        @Volatile var cursor: RecordCursor? = null
        @Volatile var detaching: Boolean = false
    }

    private val nativeInstanceBytes = nativeInstance.copyOf()
    private val pathGate = Any()
    private val pathsByAlias = LinkedHashMap<Int, AttachedPath>()
    private var nextPathAlias = 1
    private val random = SecureRandom()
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
    private var releasedClosingDelivery = false
    @Volatile private var hasPendingClosingDeliveries = false
    private var inFlightReleaseLease: Long? = null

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

    fun resolveUsage(alias: Int, generation: Long): ProtocolHostIo? {
        if (alias == 1 && generation == initialIoGeneration) return io
        return synchronized(pathGate) {
            pathsByAlias[alias]?.takeIf { it.ioGeneration == generation }?.io
        }
    }

    suspend fun submitControl(build: () -> ByteArray) = submit(build)

    suspend fun authenticate(path: ByteArray, firstOffer: ByteArray?, cursor: RecordCursor) = operation.withLock {
        check(!closing)
        submit { path }
        firstOffer?.let { submit { io.receive(it) } }
        receive(cursor, io, provisional = true)
        prefetched = cursor.stop()
    }

    fun createHandoff(usage: IProtocolAdmissionUsage, owner: PluginInstanceId): ProtocolAdmissionHandoff =
        ProtocolAdmissionHandoff.fromNative(usage, owner, state, bind = { bound ->
            lifecycle.withLock {
                check(!closing && !closed)
                val releasePrimaryUsage: suspend () -> Unit = {
                    stopPathCursor(1)
                    bound.release()
                }
                handoff.transfer(bound::send, releasePrimaryUsage)
                exactBinding = bound.binding
                val primary = AttachedPath(
                    alias = 1,
                    usageId = nativeInstanceBytes,
                    ioGeneration = initialIoGeneration,
                    connectionId = bound.binding.connectionId,
                    providerId = bound.descriptor.id,
                    connectionGeneration = bound.binding.connectionGeneration,
                    io = io,
                    releaseUsage = releasePrimaryUsage,
                )
                synchronized(pathGate) { pathsByAlias[1] = primary }
                val started = resources.launch { monitorPath(bound, reader, io, 1, isPrimary = true) }
                receiver = started
                synchronized(pathGate) { primary.readerWork = started }
                this
            }
        }, close = ::close)

    private suspend fun stopPathCursor(alias: Int) {
        val activeCursor = synchronized(pathGate) { pathsByAlias[alias]?.cursor }
        activeCursor?.stop()
    }

    private suspend fun monitorPath(
        bound: IProtocolConnectionUsage,
        pathReader: ProtocolRecordReader,
        pathIo: ProtocolHostIo,
        alias: Int,
        isPrimary: Boolean,
    ) {
        var cursor: RecordCursor? = null
        try {
            coroutineScope {
                val createdCursor = RecordCursor(pathReader, bound.receive(), this, provisional = false)
                cursor = createdCursor
                synchronized(pathGate) { pathsByAlias[alias]?.cursor = createdCursor }
                try {
                    if (isPrimary) {
                        prefetched?.let { receiveRecord(it, pathIo, provisional = false) }
                        prefetched = null
                    }
                    receive(createdCursor, pathIo, provisional = false)
                } finally {
                    synchronized(pathGate) {
                        val registered = pathsByAlias[alias]
                        if (registered?.cursor === createdCursor) registered.cursor = null
                    }
                    createdCursor.stop()
                }
            }
        } catch (cancelled: CancellationException) {
            if (cursor?.stopped != true) throw cancelled
        }
        catch (error: Exception) {
            synchronized(pathGate) { pathsByAlias[alias]?.detaching = true }
            try { tryRevokePathOnNative(alias, pathIo, 1) } catch (_: Throwable) {}
            if (closing || closed || state.phase == ProtocolSessionPhase.Authenticated || state.phase == ProtocolSessionPhase.Closed) {
                return
            }
            failure = PluginFailure(PluginFailureCode.Unavailable, "protocol-receive:" + error.javaClass.simpleName)
            companionEvents.close(error)
        }
    }

    private suspend fun receive(cursor: RecordCursor, pathIo: ProtocolHostIo, provisional: Boolean) {
        val expected = if (provisional) ProtocolSessionPhase.Authenticating else ProtocolSessionPhase.Authenticated
        while (true) {
            currentCoroutineContext().ensureActive()
            val drained = if (provisional) {
                submit { byteArrayOf() }
                true
            } else {
                commands.withLock {
                    check(!closing) { "Native session is closing" }
                    drive(byteArrayOf(), yieldOnBackpressure = true)
                }
            }
            val phase = state.phase
            if (provisional && phase == ProtocolSessionPhase.Authenticated) return
            if (phase != expected) throw IOException("Native session ended")
            val snapshot = native.snapshot
            val delayMs = if (snapshot.deadlineUs != -1L) ((snapshot.deadlineUs - now()) / 1000).coerceIn(1, 250) else 250
            val effectiveDelayMs = when {
                !drained -> minOf(delayMs, 5L)
                hasPendingClosingDeliveries -> minOf(delayMs, 10L)
                else -> delayMs
            }
            val record = cursor.takeBefore(effectiveDelayMs) ?: continue
            receiveRecord(record, pathIo, provisional)
        }
    }

    private suspend fun receiveRecord(record: ByteArray, pathIo: ProtocolHostIo, provisional: Boolean) {
        repeat(100) {
            val done = commands.withLock {
                check(!closing) { "Native session is closing" }
                val cmd = pathIo.receive(record)
                val result = native.drive(cmd, now(), 32)
                when {
                    result.status == 4 && !provisional && state.phase == ProtocolSessionPhase.Authenticated -> {
                        drive(byteArrayOf(), yieldOnBackpressure = true)
                        true
                    }
                    result.status == 5 -> {
                        drive(byteArrayOf(), yieldOnBackpressure = !provisional)
                        false
                    }
                    result.status != ProtocolSession.OK -> throw IOException("Native protocol status ${result.status}")
                    else -> {
                        releasedClosingDelivery = false
                        val more = driver.drain(64)
                        completeClosingChannelsIfNoActivePaths()
                        if (more || releasedClosingDelivery || native.snapshot.workRemaining) {
                            drive(byteArrayOf(), yieldOnBackpressure = !provisional)
                        }
                        completeClosingChannelsIfNoActivePaths()
                        true
                    }
                }
            }
            if (done) return
            delay(5)
        }
        throw IOException("Native protocol receive backpressure did not clear")
    }

    override suspend fun attachPath(usage: IProtocolConnectionUsage): ProtocolVerifiedPathSnapshot {
        currentCoroutineContext().ensureActive()
        val sessionBinding = binding
        check(!closing && !closed && getSnapshot().phase == ProtocolSessionPhase.Authenticated) {
            "Authenticated Session is required before attaching a candidate path"
        }
        require(usage.isActive && (ownerId == null || usage.ownerId == ownerId)) {
            "Candidate path usage is inactive or belongs to another protocol owner"
        }
        require(usage.binding.sessionId == sessionBinding.sessionId &&
            usage.binding.localPeer == sessionBinding.localPeer &&
            usage.binding.expectedPeer == sessionBinding.expectedPeer &&
            usage.binding.connectionId.value != UUID(0, 0) &&
            usage.binding.connectionGeneration.value > 0
        ) { "Candidate path binding does not match this authenticated Session" }
        val maxRecordBytes = minOf(usage.descriptor.maximumSendBytes, 65_575)
        require(maxRecordBytes >= 296) { "Candidate transport lacks minimum protocol record capacity (296 bytes)" }
        check(nativeInstanceBytes.any { it != 0.toByte() }) { "Session does not support multi-path attachment" }

        val entry: AttachedPath
        val addCommand: ByteArray
        val createRelease: (Int) -> (suspend () -> Unit) = { alias ->
            {
                stopPathCursor(alias)
                usage.release()
            }
        }
        synchronized(pathGate) {
            check(pathsByAlias.values.none { !it.detaching && it.connectionId == usage.binding.connectionId }) {
                "Connection is already attached to this Session"
            }
            check(pathsByAlias.size < 32) { "Session path budget exceeded" }
            val alias = Math.addExact(nextPathAlias, 1).also { nextPathAlias = it }
            val ioGen = usage.binding.connectionGeneration.value
            val usageNonce = ByteArray(16).also(random::nextBytes)
            val pathGrant = ByteArray(16).also(random::nextBytes)
            val releaseAttachedUsage = createRelease(alias)
            val pathIo = ProtocolHostIo(nativeInstanceBytes, alias, ioGen, usage::send, releaseAttachedUsage)
            val endpoint = ByteBuffer.allocate(4).order(ByteOrder.LITTLE_ENDIAN).putInt(alias).array()
            addCommand = pathIo.addPath(usageNonce, usage.binding.connectionId.value, usage.descriptor, endpoint, pathGrant, 1, probeSeedBytes = 256)
            entry = AttachedPath(
                alias = alias,
                usageId = usageNonce,
                ioGeneration = ioGen,
                connectionId = usage.binding.connectionId,
                providerId = usage.descriptor.id,
                connectionGeneration = usage.binding.connectionGeneration,
                io = pathIo,
                releaseUsage = releaseAttachedUsage,
            )
            pathsByAlias[alias] = entry
        }

        val pathReader = ProtocolRecordReader(usage.descriptor.deliveryMode, maxRecordBytes) { bytes, count, stream ->
            val hint = ProtocolSession.inspectRecord(if (bytes.size == count) bytes else bytes.copyOf(count), stream)
            val status = when (hint.status) {
                ProtocolSession.OK -> ProtocolRecordStatus.Complete
                ProtocolSession.WOULD_BLOCK -> ProtocolRecordStatus.NeedMore
                else -> ProtocolRecordStatus.Invalid
            }
            ProtocolRecordHint(status, hint.bytes.toInt())
        }
        val started = resources.launch { monitorPath(usage, pathReader, entry.io, entry.alias, isPrimary = false) }
        synchronized(pathGate) { entry.readerWork = started }

        try {
            return withTimeout(10_000) {
                submit { addCommand }
                while (true) {
                    currentCoroutineContext().ensureActive()
                    if (closing || closed || getSnapshot().phase != ProtocolSessionPhase.Authenticated) {
                        throw IOException("Session left Authenticated before candidate path reached verified state")
                    }
                    if (isPathVerified(entry)) {
                        return@withTimeout ProtocolVerifiedPathSnapshot(
                            entry.alias,
                            entry.connectionId,
                            entry.providerId,
                            entry.connectionGeneration,
                        )
                    }
                    if (entry.detaching) {
                        throw IOException("Candidate path closed before native reachability validation completed")
                    }
                    submit { byteArrayOf() }
                    delay(20)
                }
                @Suppress("UNREACHABLE_CODE")
                error("Unreachable")
            }
        } catch (error: Throwable) {
            withContext(NonCancellable) { detachPathEntry(entry, releaseDirectlyIfUnaccepted = true) }
            throw error
        }
    }

    override suspend fun detachPath(connectionId: ConnectionId): Boolean {
        currentCoroutineContext().ensureActive()
        val target = synchronized(pathGate) {
            pathsByAlias.values.firstOrNull { !it.detaching && it.connectionId == connectionId }?.also { it.detaching = true }
        } ?: return false
        detachPathEntry(target, releaseDirectlyIfUnaccepted = false)
        return true
    }

    override suspend fun requestRekey() {
        currentCoroutineContext().ensureActive()
        check(!closing && !closed && getSnapshot().phase == ProtocolSessionPhase.Authenticated) {
            "Authenticated Session is required for key epoch rotation"
        }
        val body = ByteArray(17)
        body[0] = if (incoming) 1 else 0
        val operationId = ByteArray(16).also(random::nextBytes)
        System.arraycopy(operationId, 0, body, 1, 16)
        submit { io.command(13, body) }
    }

    private fun isPathVerified(entry: AttachedPath): Boolean =
        state.getActivePathScopes().any { active ->
            active.alias == entry.alias &&
                active.generation == entry.ioGeneration &&
                active.usageId.contentEquals(entry.usageId)
        }

    private suspend fun detachPathEntry(entry: AttachedPath, releaseDirectlyIfUnaccepted: Boolean) {
        entry.detaching = true
        entry.readerWork?.let { work ->
            work.requestCancel()
            try { work.awaitCompletion() } catch (_: CancellationException) {} catch (_: Throwable) {}
        }
        var revoked = false
        if (!closing && !closed) {
            revoked = tryRevokePathOnNative(entry.alias, entry.io, 0)
        }
        if (!revoked && releaseDirectlyIfUnaccepted) {
            try { entry.releaseUsage() } catch (_: Throwable) {}
            synchronized(pathGate) {
                if (state.tryGetPathBindingNonce(entry.alias) == null) {
                    pathsByAlias.remove(entry.alias)
                }
            }
        }
    }

    private suspend fun tryRevokePathOnNative(alias: Int, pathIo: ProtocolHostIo, reason: Int): Boolean {
        val nonce = state.tryGetPathBindingNonce(alias) ?: return false
        val body = ByteBuffer.allocate(22).order(ByteOrder.LITTLE_ENDIAN)
            .putInt(alias)
            .put(nonce)
            .putShort(reason.toShort())
            .array()
        submit { pathIo.command(3, body) }
        return true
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
        for (attempt in 0 until 64) {
            currentCoroutineContext().ensureActive()
            val result = native.drive(command, now(), 32)
            if (result.status != ProtocolSession.OK && result.status != 5) throw IOException("Native protocol status ${result.status}")
            releasedClosingDelivery = false
            val more = driver.drain(64)
            completeClosingChannelsIfNoActivePaths()
            if (result.status == ProtocolSession.OK && !more && !releasedClosingDelivery && !native.snapshot.workRemaining) return true
            if (result.status == 5 && command.isNotEmpty()) {
                if (!yieldOnBackpressure || !flushedBackpressure) {
                    flushedBackpressure = true
                    val flush = native.drive(byteArrayOf(), now(), 32)
                    if (flush.status != ProtocolSession.OK && flush.status != 5)
                        throw IOException("Native protocol status ${flush.status}")
                    driver.drain(64)
                    completeClosingChannelsIfNoActivePaths()
                    continue
                }
                if (yieldOnBackpressure) return false
            }
            if (result.status == ProtocolSession.OK) command = byteArrayOf()
            if (command.isEmpty() && more && !releasedClosingDelivery && !native.snapshot.workRemaining) {
                if (yieldOnBackpressure && attempt >= 1) return input.isNotEmpty()
                if (attempt >= 1) delay(5)
            }
        }
        throw IOException("Native protocol work could not be drained")
    }

    internal class RecordCursor(reader: ProtocolRecordReader, source: Flow<ByteArray>,
        scope: CoroutineScope, provisional: Boolean) {
        private val ready = Channel<ByteArray>(1)
        private val requestNext = Channel<Unit>(1)
        private var requested = false
        @Volatile var stopped: Boolean = false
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
            stopped = true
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
        val activePaths = if (phase == ProtocolSessionPhase.Authenticated) readActivePathSnapshots() else emptyList()
        return ProtocolSessionSnapshot(
            exact,
            phase,
            if (phase == ProtocolSessionPhase.Authenticated) state.peerCapabilities() else emptyList(),
            failed,
            activePaths,
        )
    }

    private fun readActivePathSnapshots(): List<ProtocolVerifiedPathSnapshot> {
        val scopes = state.getActivePathScopes()
        if (scopes.isEmpty()) return emptyList()
        return synchronized(pathGate) {
            scopes.mapNotNull { scope ->
                val registered = pathsByAlias[scope.alias]
                if (registered != null && registered.ioGeneration == scope.generation && registered.usageId.contentEquals(scope.usageId)) {
                    ProtocolVerifiedPathSnapshot(
                        scope.alias,
                        registered.connectionId,
                        registered.providerId,
                        registered.connectionGeneration,
                    )
                } else null
            }
        }
    }

    override fun watch(): Flow<ProtocolSessionSnapshot> = flow {
        var previous: ProtocolSessionSnapshot? = null
        while (true) {
            val snapshot = getSnapshot()
            if (snapshot.phase != previous?.phase || snapshot.failure != previous?.failure ||
                snapshot.peerCapabilities != previous?.peerCapabilities ||
                snapshot.activePaths != previous?.activePaths
            ) emit(snapshot)
            if (snapshot.phase in setOf(ProtocolSessionPhase.Closed, ProtocolSessionPhase.Failed, ProtocolSessionPhase.Revoked))
                break
            previous = snapshot
            delay(100)
        }
    }

    override fun getCurrentAuthorizationMode(binding: ProtocolSessionBinding): ProtocolAuthorizationMode? =
        if (isCurrent(binding)) state.authorizationMode() else null

    override fun getTemporaryDeadlineMonotonicUs(binding: ProtocolSessionBinding): Long? =
        if (isCurrent(binding)) state.temporaryDeadlineMonotonicUs() else null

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
                    val allowedProviders = resolveDefaultAllowedProviders()
                    val created = NativeAudioSendLease(
                        this, BusinessInstanceId(companionTxOwner), ExecutionGeneration.from(1),
                        ChannelId.parse("companion/control"), ChannelFlowDirection.SendOnly,
                        ProtocolHostCapabilities.COMPANION_SERVICE, ProtocolHostCapabilities.COMPANION_VERSION,
                        ProtocolHostCapabilities.COMPANION_PURPOSE, audioCommands.sendMask, allowedProviders, isCompanion = true,
                    )
                    companionTx = created
                    openingLease = created
                    try {
                        val accepted = withContext(NonCancellable) {
                            drive(audioCommands.open(companionTxOwner,
                                ProtocolHostCapabilities.COMPANION_SERVICE, ProtocolHostCapabilities.COMPANION_VERSION,
                                ProtocolHostCapabilities.COMPANION_PURPOSE, audioCommands.sendMask, allowedProviders),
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

    private fun resolveDefaultAllowedProviders(): List<String> {
        val list = ArrayList<String>(16)
        val seen = HashSet<String>()
        fun add(candidate: String?) {
            if (list.size >= 16 || candidate.isNullOrEmpty() || candidate.any(Char::isISOControl) ||
                candidate.encodeToByteArray().size > 128) return
            if (seen.add(candidate)) list.add(candidate)
        }
        add(primaryProvider)
        synchronized(pathGate) {
            pathsByAlias.values.forEach { if (!it.detaching) add(it.providerId.value) }
        }
        transportProviders().forEach { descriptor ->
            if (descriptor.maximumSendBytes >= 296) add(descriptor.id.value)
        }
        return list
    }

    private fun resolveRequestedProviders(requested: List<TransportProviderId>?): List<String> {
        val hostAllowed = resolveDefaultAllowedProviders()
        if (requested == null) return hostAllowed
        require(requested.size in 1..16 && requested.distinct().size == requested.size) {
            "Channel requires 1 to 16 unique providers"
        }
        val hostSet = hostAllowed.toHashSet()
        check(requested.all { it.value in hostSet }) {
            "Channel provider is not authorized or lacks minimum protocol record capacity"
        }
        return requested.map { it.value }
    }

    override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease =
        openChannelCore(owner, request, channel, purpose, direction, allowedProviders = null, resources)

    override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, allowedProviders: List<TransportProviderId>,
        resources: IResourceScope): IChannelLease =
        openChannelCore(owner, request, channel, purpose, direction, allowedProviders, resources)

    private suspend fun openChannelCore(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, allowedProviders: List<TransportProviderId>?,
        resources: IResourceScope): IChannelLease {
        var created: NativeAudioSendLease? = null
        try {
            for (retry in 0 until 200) {
                val submitted = commands.withLock {
                    check(!closing && isCurrent(binding) &&
                        (request.scope as? BusinessScope.PeerScope)?.peerId == binding.expectedPeer &&
                        owner.value != UUID(0, 0) && request.id.value != UUID(0, 0)) {
                        "Channel has no current authorization"
                    }
                    val resolvedProviders = resolveRequestedProviders(allowedProviders)
                    val spec = ProtocolHostCapabilities.resolveWireChannel(
                        purpose, channel, direction, incoming, localCapabilities, state.peerCapabilities())
                    check(!hasConflictingChannel(channel, request.id)) { "Business Channel is already bound" }
                    val instance = created ?: NativeAudioSendLease(
                        this, request.id, request.generation, channel, direction,
                        spec.service, spec.version, spec.purpose, spec.directions, resolvedProviders, isCompanion = false,
                    ).also { created = it }
                    if (spec.proposes) {
                        openingLease = instance
                        try {
                            val accepted = withContext(NonCancellable) {
                                drive(audioCommands.open(request.id.value, spec.service, spec.version, spec.purpose, spec.directions, instance.allowedProviders),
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
                        val matched = tryTakePendingProposal(spec.service, spec.version, spec.purpose, spec.directions, instance.allowedProviders)
                        if (matched != null) {
                            val leaseProviderSet = instance.allowedProviders.toHashSet()
                            val acceptedProviders = matched.proposedProviders.filter { it in leaseProviderSet }
                            instance.alias = matched.alias
                            channelsByAlias[matched.alias] = instance
                            try {
                                val accepted = withContext(NonCancellable) {
                                    drive(audioCommands.decide(matched, instance.ownerId.value, spec.directions, acceptedProviders),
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

    private fun tryTakePendingProposal(
        service: String,
        version: String,
        purpose: String,
        directions: Byte,
        allowedProviders: List<String>,
    ): NativeAudioChannel.Proposal? {
        val allowedSet = allowedProviders.toHashSet()
        val index = pendingProposals.indexOfFirst {
            it.service == service && it.version == version && it.purpose == purpose && it.directions == directions &&
                it.proposedProviders.any { p -> p in allowedSet }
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
                if (closing || (lease.closing && !lease.remoteClosing) || channelsByAlias[lease.alias] !== lease)
                    throw IOException("Channel has closed")
                if (!lease.deliveries.containsKey(delivery.lease)) return@withLock true
                val receipt = releaseChannelMessage(lease, delivery)
                inFlightReleaseLease = delivery.lease
                try {
                    if (drive(receipt.command, yieldOnBackpressure = true)) {
                        receipt.accepted?.invoke()
                        true
                    } else false
                } finally {
                    inFlightReleaseLease = null
                }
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
                if (closing || failure != null ||
                    native.snapshot.phase in setOf(7, 8, 9, 10, 11) ||
                    state.phase in setOf(ProtocolSessionPhase.Recovering, ProtocolSessionPhase.Revoked, ProtocolSessionPhase.Closed, ProtocolSessionPhase.Failed) ||
                    state.getActivePathScopes().isEmpty() ||
                    lease.alias == 0 || channelsByAlias[lease.alias] !== lease
                ) {
                    if (lease.deliveries.isEmpty()) removeChannelReference(lease)
                    lease.closed.complete(Unit)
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
                            if (closing || failure != null || native.snapshot.phase in setOf(7, 8, 9, 10, 11) ||
                                state.phase != ProtocolSessionPhase.Authenticated || state.getActivePathScopes().isEmpty()
                            ) {
                                if (lease.deliveries.isEmpty()) removeChannelReference(lease)
                                lease.closed.complete(Unit)
                                return
                            }
                            true
                        } else if (error.message?.startsWith("Native protocol status ") == true && state.phase != ProtocolSessionPhase.Authenticated) {
                            if (lease.deliveries.isEmpty()) removeChannelReference(lease)
                            lease.closed.complete(Unit)
                            return
                        } else throw error
                    }
                }
            }
            if (done) break
            delay(5)
        }
        if (waitClose) withTimeout(30_000) { lease.closed.await() }
    }

    private fun updatePendingClosingDeliveriesFlag() {
        hasPendingClosingDeliveries = channelsByAlias.values.any { it.closing && it.deliveries.isNotEmpty() }
    }

    private fun completeClosingChannelsIfNoActivePaths() {
        if (!closing && failure == null &&
            native.snapshot.phase !in setOf(7, 8, 9, 10, 11) &&
            state.phase !in setOf(ProtocolSessionPhase.Recovering, ProtocolSessionPhase.Revoked, ProtocolSessionPhase.Closed, ProtocolSessionPhase.Failed) &&
            state.getActivePathScopes().isNotEmpty()
        ) {
            updatePendingClosingDeliveriesFlag()
            return
        }
        for (lease in channelsByAlias.values.toList()) {
            if (!lease.closing) continue
            if (lease.deliveries.isEmpty()) removeChannelReference(lease)
            lease.closed.complete(Unit)
        }
        updatePendingClosingDeliveriesFlag()
    }

    fun releaseClosingChannelMessage(): ProtocolHostReceipt? =
        releaseClosingChannelMessageWithLease()?.second

    private fun releaseClosingChannelMessageWithLease(): Pair<Long, ProtocolHostReceipt>? {
        for (lease in channelsByAlias.values) {
            if (!lease.closing || lease.deliveries.isEmpty()) continue
            for (delivery in lease.deliveries.values) {
                if (inFlightReleaseLease == delivery.lease) continue
                return delivery.lease to releaseChannelMessage(lease, delivery)
            }
        }
        return null
    }

    private fun releaseChannelMessage(lease: NativeAudioSendLease, delivery: ProtocolHostMessage.Delivery): ProtocolHostReceipt =
        ProtocolHostReceipt(delivery.owner.release(delivery)) {
            releasedClosingDelivery = true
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
                val defaultAllowed = resolveDefaultAllowedProviders()
                val defaultSet = defaultAllowed.toHashSet()
                val proposal = audioCommands.readProposal(output) { it in defaultSet }
                val bound = exactBinding
                if (!proposal.valid || bound == null || !isCurrent(bound))
                    return ProtocolHostReceipt(audioCommands.decide(proposal, null))

                if (proposal.service == ProtocolHostCapabilities.COMPANION_SERVICE &&
                    proposal.version == ProtocolHostCapabilities.COMPANION_VERSION &&
                    proposal.purpose == ProtocolHostCapabilities.COMPANION_PURPOSE &&
                    proposal.directions == audioCommands.receiveMask &&
                    localCapabilitiesPublished && companionRx == null) {
                    val acceptedProviders = proposal.proposedProviders.filter { it in defaultSet }
                    if (acceptedProviders.isEmpty())
                        return ProtocolHostReceipt(audioCommands.decide(proposal, null))
                    val rx = NativeAudioSendLease(
                        this, BusinessInstanceId(companionRxOwner), ExecutionGeneration.from(1),
                        ChannelId.parse("companion/control"), ChannelFlowDirection.ReceiveOnly,
                        proposal.service, proposal.version, proposal.purpose, proposal.directions, acceptedProviders, isCompanion = true,
                    ).apply { alias = proposal.alias }
                    companionRx = rx
                    channelsByAlias[proposal.alias] = rx
                    return ProtocolHostReceipt(audioCommands.decide(proposal, companionRxOwner, proposal.directions, acceptedProviders))
                }

                val waitingIndex = waitingChannels.indexOfFirst {
                    !it.closing && it.alias == 0 &&
                        it.wireService == proposal.service && it.wireVersion == proposal.version &&
                        it.wirePurpose == proposal.purpose && it.wireDirections == proposal.directions &&
                        proposal.proposedProviders.any { p -> p in it.allowedProviders }
                }
                if (waitingIndex >= 0) {
                    val waiting = waitingChannels.removeAt(waitingIndex)
                    waiting.alias = proposal.alias
                    channelsByAlias[proposal.alias] = waiting
                    val acceptedProviders = proposal.proposedProviders.filter { it in waiting.allowedProviders }
                    return ProtocolHostReceipt(audioCommands.decide(proposal, waiting.ownerId.value, waiting.wireDirections, acceptedProviders))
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
                if (lease.closing) return ProtocolHostReceipt(owner.release(delivery)) {
                    releasedClosingDelivery = true
                }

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
            val attachedReaders = synchronized(pathGate) { pathsByAlias.values.mapNotNull { it.readerWork } }
            receiver?.let { owned ->
                owned.requestCancel()
                try { owned.awaitCompletion() } catch (_: CancellationException) { }
            }
            for (extra in attachedReaders) {
                if (extra !== receiver) {
                    extra.requestCancel()
                    try { extra.awaitCompletion() } catch (_: CancellationException) { } catch (_: Throwable) { }
                }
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
                    try {
                        stopNative()
                    } finally {
                        for (lease in channelsByAlias.values) lease.closed.complete(Unit)
                        channelsByAlias.clear()
                        companionTx = null
                        companionRx = null
                    }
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
            releaseClosingChannelMessageWithLease()?.let { (releaseLease, release) ->
                inFlightReleaseLease = releaseLease
                try {
                    drive(release.command)
                    release.accepted?.invoke()
                } finally {
                    inFlightReleaseLease = null
                }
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
