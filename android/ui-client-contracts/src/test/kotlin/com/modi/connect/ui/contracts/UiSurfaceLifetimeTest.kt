package com.modi.connect.ui.contracts

import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class UiSurfaceLifetimeTest {
    @Test fun `stopping one UI waits for tracked Compose jobs but never cancels another surface`() = runBlocking {
        val first = UiSurfaceLifetime(Dispatchers.Unconfined)
        val second = UiSurfaceLifetime(Dispatchers.Unconfined)
        val cleanupEntered = CompletableDeferred<Unit>()
        val finish = CompletableDeferred<Unit>()
        val composeScope = CoroutineScope(SupervisorJob() + Dispatchers.Unconfined)
        composeScope.launch(start = CoroutineStart.UNDISPATCHED) {
            try { awaitCancellation() } finally { withContext(NonCancellable) { cleanupEntered.complete(Unit); finish.await() } }
        }
        first.track(checkNotNull(composeScope.coroutineContext[Job]))
        val stopped = async(start = CoroutineStart.UNDISPATCHED) { first.stop() }
        cleanupEntered.await(); assertFalse(stopped.isCompleted)
        assertTrue(second.scope.isActive); assertTrue(second.visible.value)
        finish.complete(Unit); stopped.await(); second.stop()
    }
    @Test fun `stop waits for composition detach and real owned worker cleanup`() = runBlocking {
        val ui = UiSurfaceLifetime(Dispatchers.Unconfined)
        val cleanupEntered = CompletableDeferred<Unit>()
        val finish = CompletableDeferred<Unit>()
        ui.attach()
        ui.scope.launch(start = CoroutineStart.UNDISPATCHED) {
            try { awaitCancellation() } finally { withContext(NonCancellable) { cleanupEntered.complete(Unit); finish.await() } }
        }
        val stopped = async(start = CoroutineStart.UNDISPATCHED) { ui.stop() }
        assertFalse(ui.visible.value); assertFalse(stopped.isCompleted)
        ui.detach(); cleanupEntered.await(); assertFalse(stopped.isCompleted)
        finish.complete(Unit); stopped.await(); assertTrue(ui.isStopped)
        ui.stop()
        assertFalse(ui.tryAttach())
    }

    @Test fun `cancelling waiter does not cancel retained cleanup or permit premature restart`() = runBlocking {
        val ui = UiSurfaceLifetime(Dispatchers.Unconfined)
        val finish = CompletableDeferred<Unit>()
        ui.defer { finish.await() }
        val first = launch(start = CoroutineStart.UNDISPATCHED) { ui.stop() }
        first.cancelAndJoin()
        assertFalse(ui.isStopped); assertFalse(ui.tryAttach())
        val second = async(start = CoroutineStart.UNDISPATCHED) { ui.stop() }
        assertFalse(second.isCompleted)
        finish.complete(Unit); second.await(); assertTrue(ui.isStopped)
    }

    @Test fun `failed cleanup is retained and never reports stopped`() = runBlocking {
        val ui = UiSurfaceLifetime(Dispatchers.Unconfined)
        var calls = 0
        ui.defer { calls++; error("native resource did not release") }
        repeat(2) {
            try { ui.stop(); fail("Expected retained failure") } catch (_: IllegalStateException) { }
        }
        assertEquals(1, calls); assertFalse(ui.isStopped); assertFalse(ui.tryAttach())
    }
}
