package com.modi.connect.protocoladapter

import com.modi.connect.core.transports.TransportSendReceipt
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class ProtocolUsageHandoffTest {
    @Test fun nativeCleanupCanRetryAFailedFinalReleaseWithoutReopeningTheUsage() = runBlocking {
        val firstRelease = CompletableDeferred<Unit>()
        var releases = 0
        val use = ProtocolUsageHandoff { error("Unexpected provisional write") }
        use.transfer({ error("Unexpected bound write") }, { if (++releases == 1) firstRelease.await() })
        val first = async(start = CoroutineStart.UNDISPATCHED) { runCatching { use.release() } }
        val duplicate = async(start = CoroutineStart.UNDISPATCHED) { runCatching { use.release() } }
        assertEquals(1, releases)
        firstRelease.completeExceptionally(IOException("Synthetic release failure"))
        assertTrue(first.await().exceptionOrNull() is IOException)
        assertTrue(duplicate.await().exceptionOrNull() is IOException)
        assertTrue(runCatching { use.send(byteArrayOf(1)) }.exceptionOrNull() is IllegalStateException)
        use.release()
        use.release()
        assertEquals(2, releases)
    }

    @Test fun transferWaitsForProvisionalWriteAndReleasesOnlyTheFinalUsage() = runBlocking {
        val writeReceipt = CompletableDeferred<TransportSendReceipt>()
        var finalWrites = 0
        var releases = 0
        val usage = ProtocolUsageHandoff { writeReceipt.await() }
        val oldWrite = async(start = CoroutineStart.UNDISPATCHED) { usage.send(byteArrayOf(1)) }
        val transfer = async(start = CoroutineStart.UNDISPATCHED) {
            usage.transfer({ finalWrites++; TransportSendReceipt(it.size) }, { releases++ })
        }
        assertFalse(transfer.isCompleted)
        assertTrue(runCatching { usage.send(byteArrayOf(2)) }.exceptionOrNull() is IllegalStateException)
        writeReceipt.complete(TransportSendReceipt(1))
        oldWrite.await()
        transfer.await()
        assertEquals(1, usage.send(byteArrayOf(3)).bytesTransferred)
        assertEquals(1, finalWrites)
        usage.release()
        usage.release()
        assertEquals(1, releases)
    }
}
