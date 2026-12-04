package com.modi.connect.protocoladapter

import cn.modiconnect.protocol.ProtocolSession
import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.selects.onTimeout
import kotlinx.coroutines.channels.getOrElse
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.io.EOFException
import java.io.IOException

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
) : IProtocolSessionLease, IProtocolAuthorizationStatus, IProtocolLocalCapabilities {
    private val lifecycle = Mutex()
    private val operation = Mutex()
    private val commands = Mutex()
    private var capabilitiesRevision = 0L
    @Volatile private var exactBinding: ProtocolSessionBinding? = null
    override val binding: ProtocolSessionBinding get() = checkNotNull(exactBinding)
    @Volatile private var failure: PluginFailure? = null
    @Volatile private var closing = false
    @Volatile private var closed = false
    private var prefetched: ByteArray? = null
    private var receiver: IOwnedWork? = null
    private var audio: NativeAudioSendLease? = null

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
                    prefetched?.let { submit { io.receive(it) } }
                    prefetched = null
                    receive(cursor, provisional = false)
                } finally { cursor.stop() }
            }
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (error: Exception) {
            failure = PluginFailure(PluginFailureCode.Unavailable, "protocol-receive:" + error.javaClass.simpleName)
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
            submit { io.receive(record) }
        }
    }

    private suspend fun submit(build: () -> ByteArray): Unit = commands.withLock {
        check(!closing) { "Native session is closing" }
        drive(build())
    }

    private suspend fun drive(input: ByteArray, yieldOnBackpressure: Boolean = false): Boolean {
        var command = input
        repeat(64) {
            currentCoroutineContext().ensureActive()
            val result = native.drive(command, now(), 32)
            if (result.status != ProtocolSession.OK && result.status != 5) throw IOException("Native protocol status ${result.status}")
            val more = driver.drain(64)
            if (result.status == ProtocolSession.OK && !more && !native.snapshot.workRemaining) return true
            if (result.status == 5 && yieldOnBackpressure && command === input) return false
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

    override suspend fun updateLocalCapabilities(capabilities: List<ProvidedService>) = submit {
        check(getSnapshot().phase == ProtocolSessionPhase.Authenticated) { "Session cannot publish capabilities" }
        capabilitiesRevision = Math.addExact(capabilitiesRevision, 1L)
        io.command(18, ProtocolHostCapabilities.encode(capabilities, capabilitiesRevision, incoming))
    }

    override suspend fun openChannel(owner: PluginInstanceId, request: BusinessInstanceRequest, channel: ChannelId,
        purpose: CapabilityId, direction: ChannelFlowDirection, resources: IResourceScope): IChannelLease {
        if (channel.value != "audio/primary" || purpose.value != ProtocolHostCapabilities.AUDIO_SEND ||
            direction != ChannelFlowDirection.SendOnly)
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST")
        val lease = NativeAudioSendLease(this, request, channel)
        try {
            commands.withLock {
                check(!closing && isCurrent(binding) && (request.scope as? BusinessScope.PeerScope)?.peerId == binding.expectedPeer) {
                    "Audio Channel has no current authorization"
                }
                check(audio == null) { "An audio Channel is already bound" }
                audio = lease
                try { withContext(NonCancellable) { drive(audioCommands.open(request.id.value)) } }
                catch (error: Exception) {
                    if (lease.alias == 0) audio = null
                    throw error
                }
            }
            withTimeout(30_000) { lease.ready.await() }
            return lease
        } catch (error: Throwable) {
            try { lease.release() } catch (cleanup: Exception) { error.addSuppressed(cleanup) }
            throw error
        }
    }

    private fun requireAudio(lease: NativeAudioSendLease) {
        check(audio === lease && lease.accepted && !lease.closing && !closing && isCurrent(binding)) {
            "Audio Channel has closed"
        }
    }

    suspend fun sendAudio(lease: NativeAudioSendLease, payload: ByteArray): Boolean = commands.withLock {
        requireAudio(lease)
        drive(audioCommands.send(lease.alias, lease.ownerId.value, payload), yieldOnBackpressure = true)
    }

    suspend fun updateAudio(lease: NativeAudioSendLease, properties: ChannelProperties) = submit {
        requireAudio(lease)
        audioCommands.update(lease.alias, lease.ownerId.value, properties)
    }

    suspend fun closeAudio(lease: NativeAudioSendLease): Boolean = commands.withLock {
        if (audio !== lease || closing || failure != null) return@withLock false
        if (!lease.closing) {
            lease.closing = true
            lease.properties.close()
            if (lease.accepted) drive(audioCommands.close(lease.alias, lease.ownerId.value))
        }
        true
    }

    fun observeChannel(opcode: Int, output: ByteArray): ProtocolHostReceipt? {
        if (opcode == 5) return ProtocolHostReceipt(audioCommands.reject(output))
        val lease = audio ?: return null
        when (opcode) {
            8 -> {
                val (alias, phase, reason) = audioCommands.phase(output)
                if (phase == 1 && lease.alias == 0) lease.alias = alias
                if (alias != lease.alias) return null
                when (phase) {
                    3 -> {
                        lease.accepted = true
                        if (lease.closing) return ProtocolHostReceipt(audioCommands.close(alias, lease.ownerId.value))
                        lease.ready.complete(Unit)
                    }
                    4, 5, 6 -> {
                        lease.closing = true
                        lease.properties.close()
                        lease.ready.completeExceptionally(IOException("Native audio Channel ended with reason " + reason))
                        if (phase == 4 || phase == 6) {
                            audio = null
                            lease.closed.complete(Unit)
                        }
                    }
                }
            }
            10 -> {
                val body = audioCommands.read(10, output)
                if (body.remaining() == 12 && body.get().toInt() == 2 &&
                    (lease.alias == 0 || body.long == (lease.alias.toLong() and 0xffffffffL))) {
                    lease.closing = true
                    lease.properties.close()
                    val error = IOException("Native audio Channel failed")
                    lease.ready.completeExceptionally(error)
                    lease.closed.completeExceptionally(error)
                    if (lease.alias == 0) audio = null
                }
            }
            11 -> {
                val (alias, revision, snapshot) = audioCommands.properties(output)
                if (lease.alias == alias && !lease.closing) {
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
            receiver?.let { owned ->
                owned.requestCancel()
                try { owned.awaitCompletion() } catch (_: CancellationException) { }
            }
            operation.withLock {
                commands.withLock {
                    audio?.let { lease ->
                        lease.closing = true
                        lease.properties.close()
                        lease.ready.cancel()
                        lease.closed.complete(Unit)
                    }
                    stopNative()
                    audio = null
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
