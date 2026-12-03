package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelProperties
import com.modi.connect.core.channels.IChannelLease
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.BusinessInstanceRequest
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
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
    request: BusinessInstanceRequest,
    override val channelId: ChannelId,
) : IChannelLease {
    override val ownerId = request.id
    override val generation = request.generation
    override val sessionId get() = session.binding.sessionId
    val ready = CompletableDeferred<Unit>()
    val closed = CompletableDeferred<Unit>()
    val properties = Channel<ChannelProperties>(Channel.CONFLATED)
    var alias = 0
    var accepted = false
    var closing = false
    var revision = 0L

    override suspend fun send(payload: ByteArray): Unit = withTimeout(5_000) {
        while (!session.sendAudio(this@NativeAudioSendLease, payload)) delay(10)
    }

    override fun receive(): Flow<ByteArray> = flow { throw IOException("Send-only Channel") }

    override suspend fun updateLocalProperties(properties: ChannelProperties) =
        session.updateAudio(this, properties)

    override fun watchPeerProperties(): Flow<ChannelProperties> = properties.receiveAsFlow()

    override suspend fun release() = withContext(NonCancellable) {
        if (session.closeAudio(this@NativeAudioSendLease)) withTimeout(30_000) { closed.await() }
    }
}
