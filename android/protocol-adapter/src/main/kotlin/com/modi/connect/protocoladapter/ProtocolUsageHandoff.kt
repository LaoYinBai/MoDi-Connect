package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportSendReceipt
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext

/** Retains the native Path while its host write and cleanup owner changes once. */
internal class ProtocolUsageHandoff(provisional: suspend (ByteArray) -> TransportSendReceipt) {
    private val gate = Any()
    private var send = provisional
    private var release: (suspend () -> Unit)? = null
    private var releasing: CompletableDeferred<Unit>? = null
    private var transferring = false
    private var released = false
    private var inFlight = 0
    private var drained = CompletableDeferred(Unit)

    suspend fun send(bytes: ByteArray): TransportSendReceipt {
        val writer = synchronized(gate) {
            check(!transferring && !released) { "Protocol usage is not writable" }
            if (inFlight++ == 0) drained = CompletableDeferred()
            send
        }
        try {
            return writer(bytes)
        } finally {
            synchronized(gate) { if (--inFlight == 0) drained.complete(Unit) }
        }
    }

    suspend fun transfer(writer: suspend (ByteArray) -> TransportSendReceipt, cleanup: suspend () -> Unit) {
        val wait = synchronized(gate) {
            check(!released && !transferring && release == null) { "Protocol usage cannot be transferred" }
            transferring = true
            drained
        }
        try {
            wait.await()
            currentCoroutineContext().ensureActive()
            synchronized(gate) {
                check(!released) { "Protocol usage already closed" }
                send = writer
                release = cleanup
            }
        } finally {
            synchronized(gate) { transferring = false }
        }
    }

    suspend fun release() = withContext(NonCancellable) {
        val existing: CompletableDeferred<Unit>?
        val completion: CompletableDeferred<Unit>
        val wait: CompletableDeferred<Unit>
        val cleanup: (suspend () -> Unit)?
        synchronized(gate) {
            released = true
            existing = releasing?.takeUnless { it.isCancelled }
            completion = existing ?: CompletableDeferred<Unit>().also { releasing = it }
            wait = drained
            cleanup = release
        }
        if (existing == null) {
            try {
                wait.await()
                cleanup?.invoke()
                completion.complete(Unit)
            } catch (failure: Throwable) {
                completion.completeExceptionally(failure)
            }
        }
        completion.await()
    }
}
