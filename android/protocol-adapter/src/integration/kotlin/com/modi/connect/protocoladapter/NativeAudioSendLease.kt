package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.channels.ChannelMessage
import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.IChannelMessageLease
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.BusinessInstanceId
import com.modi.connect.core.plugins.ExecutionGeneration
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.GlobalScope
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.receiveAsFlow
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import java.io.IOException

internal class NativeAudioSendLease(
    private val session: NativeIntegrationSession,
    override val ownerId: BusinessInstanceId,
    override val generation: ExecutionGeneration,
    override val channelId: ChannelId,
    private val direction: ChannelFlowDirection,
    val wireService: String,
    val wireVersion: String,
    val wirePurpose: String,
    val wireDirections: Byte,
    val allowedProviders: List<String>,
    val isCompanion: Boolean,
) : IChannelMessageLease {
    override val sessionId get() = session.binding.sessionId
    val ready = CompletableDeferred<Unit>()
    val closed = CompletableDeferred<Unit>()
    val messages = Channel<ProtocolHostMessage.Delivery>(32)
    val properties = Channel<ChannelProperties>(Channel.CONFLATED)
    val deliveries = LinkedHashMap<Long, ProtocolHostMessage.Delivery>()
    var messageOwner: ProtocolHostMessage? = null
    var alias = 0
    var accepted = false
    var closing = false
    var remoteClosing = false
    var revision = 0L
    private val releaseGate = Any()
    private var releaseOp: Deferred<Unit>? = null

    override suspend fun send(payload: ByteArray) {
        if (direction == ChannelFlowDirection.ReceiveOnly)
            throw IOException("Receive-only Channel")
        withTimeout(5_000) {
            while (!session.sendChannel(this@NativeAudioSendLease, payload)) delay(10)
        }
    }

    override fun receive(): Flow<ByteArray> {
        if (direction == ChannelFlowDirection.SendOnly)
            return flow { throw IOException("Send-only Channel") }
        return flow {
            receiveMessages().collect { emit(it.payload) }
        }
    }

    override fun receiveMessages(): Flow<ChannelMessage> {
        if (direction == ChannelFlowDirection.SendOnly)
            return flow { throw IOException("Send-only Channel") }
        return flow {
            for (delivery in messages) {
                session.receiveChannelMessage(this@NativeAudioSendLease, delivery)
                emit(delivery.message)
            }
        }
    }

    override suspend fun updateLocalProperties(properties: ChannelProperties) =
        session.updateChannelProperties(this, properties)

    override fun watchPeerProperties(): Flow<ChannelProperties> = properties.receiveAsFlow()

    override suspend fun release() = withContext(NonCancellable) {
        val op = synchronized(releaseGate) {
            releaseOp ?: @OptIn(kotlinx.coroutines.DelicateCoroutinesApi::class)
            GlobalScope.async(Dispatchers.Default, start = CoroutineStart.LAZY) {
                session.releaseChannel(this@NativeAudioSendLease)
            }.also { releaseOp = it }
        }
        op.start()
        op.await()
    }
}
