package com.modi.connect.state

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.TransportProviderId
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files

class DurableRecoveryOperationTest {
    @Test fun `five failed authenticated restorations share one budget and one notification`() = runBlocking {
        val path = Files.createTempDirectory("nextcore-recovery").toFile(); val state = NextCoreStateStore.open(path)
        try {
            state.remember(PeerId.parse("remote"), null); state.beginManualRecovery("client.audio", PeerId.parse("remote"), TransportProviderId.parse("test.wan"))
            var attempts = 0; var notifications = 0
            val operation = DurableRecoveryOperation(state, "client.audio", { true }, {}, { attempts++; false }, { notifications++ }, 0)
            coroutineScope { val a = async { operation.run() }; val b = async { operation.run() }; a.await(); b.await() }
            operation.run(); assertEquals(5, attempts); assertEquals(1, notifications)
            assertEquals(RecoveryPhase.Exhausted, state.getSnapshot().recoveries.single().phase); operation.stop()
        } finally { state.close(); check(path.deleteRecursively()) }
    }
    @Test fun `Stop is durable and joins a late callback without allowing late success`() = runBlocking {
        val path = Files.createTempDirectory("nextcore-recovery").toFile(); val state = NextCoreStateStore.open(path)
        try {
            state.remember(PeerId.parse("remote"), null); state.beginManualRecovery("client.audio", PeerId.parse("remote"), TransportProviderId.parse("test.wan"))
            val entered = CompletableDeferred<Unit>(); val returned = CompletableDeferred<Unit>(); var attempts = 0
            val operation = DurableRecoveryOperation(state, "client.audio", { true }, {}, {
                attempts++; withContext(NonCancellable) { entered.complete(Unit); returned.await() }; true
            }, { error("No notification after Stop") }, 0)
            val run = async { operation.run() }; withTimeout(3000) { entered.await() }
            val stop = async(start = CoroutineStart.UNDISPATCHED) { operation.stop() }
            assertEquals(RecoveryPhase.Stopped, state.getSnapshot().recoveries.single().phase); assertFalse(stop.isCompleted)
            returned.complete(Unit); withTimeout(3000) { stop.await(); run.await() }
            operation.run(); assertEquals(1, attempts); assertEquals(RecoveryPhase.Stopped, state.getSnapshot().recoveries.single().phase)
        } finally { state.close(); check(path.deleteRecursively()) }
    }
    @Test fun `old episode Stop cannot overwrite a newer explicitly authorized cycle`() = runBlocking {
        val path = Files.createTempDirectory("nextcore-recovery").toFile(); val state = NextCoreStateStore.open(path)
        try {
            val peer = PeerId.parse("remote"); val provider = TransportProviderId.parse("test.wan")
            state.remember(peer, null); state.beginManualRecovery("client.audio", peer, provider)
            val old = DurableRecoveryOperation(state, "client.audio", { true }, {}, { true }, {}, 0)
            assertTrue(old.run()); val cycle = state.beginManualRecovery("client.audio", peer, provider); old.stop()
            assertEquals(cycle, state.getSnapshot().recoveries.single().cycle)
            assertEquals(RecoveryPhase.Allowed, state.getSnapshot().recoveries.single().phase)
        } finally { state.close(); check(path.deleteRecursively()) }
    }
    @Test fun `losing authority during cleanup never spends a retry or connects`() = runBlocking {
        val path = Files.createTempDirectory("nextcore-recovery").toFile()
        val state = NextCoreStateStore.open(path)
        try {
            val peer = PeerId.parse("remote")
            state.remember(peer, null)
            state.beginManualRecovery("client.audio", peer, TransportProviderId.parse("test.wan"))
            var authorized = true
            var restores = 0
            val episode = DurableRecoveryOperation(state, "client.audio", { authorized }, { authorized = false },
                { restores++; true }, { error("No exhaustion") }, 0)
            assertFalse(episode.run())
            val record = state.getSnapshot().recoveries.single()
            assertEquals(RecoveryPhase.Stopped, record.phase)
            assertEquals(0, record.attempts)
            assertEquals(0, restores)
            episode.stop()
        } finally { state.close(); check(path.deleteRecursively()) }
    }
    @Test fun `reported restore cleanup failure blocks every subsequent attempt`() = runBlocking {
        val path = Files.createTempDirectory("nextcore-recovery").toFile(); val state = NextCoreStateStore.open(path)
        try {
            val peer = PeerId.parse("remote"); val provider = TransportProviderId.parse("test.wan")
            state.remember(peer, null); state.beginManualRecovery("client.audio", peer, provider); var attempts = 0
            val operation = DurableRecoveryOperation(state, "client.audio", { true }, {}, {
                attempts++; throw com.modi.connect.core.plugins.ServiceAccessException(com.modi.connect.core.plugins.PluginFailureCode.CleanupIncomplete)
            }, { error("Not exhaustion") }, 0)
            assertTrue(runCatching { operation.run() }.isFailure); assertEquals(1, attempts)
            assertEquals(RecoveryPhase.CleanupBlocked, state.getSnapshot().recoveries.single().phase)
            assertTrue(runCatching { operation.stop() }.isFailure)
        } finally { state.close(); check(path.deleteRecursively()) }
    }
}
