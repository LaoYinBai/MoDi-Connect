package com.modi.connect.runtime

import java.io.IOException
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class OwnedResourceScopeTest {
    @Test fun `stop merges waiters and cleans effects in reverse order`() = runBlocking<Unit> {
        val scope = OwnedResourceScope()
        val order = mutableListOf<Int>()
        scope.defer { order.add(1); Unit }
        scope.defer { order.add(2); Unit }
        val entered = CompletableDeferred<Unit>()
        val work = scope.launch { entered.complete(Unit); awaitCancellation() }
        withTimeout(3000) { entered.await() }
        coroutineScope { listOf(async { scope.stop() }, async { scope.stop() }).awaitAll() }
        assertEquals(ResourceScopeState.Stopped, scope.state)
        assertEquals(listOf(2, 1), order)
        assertTrue(runCatching { work.awaitCompletion() }.exceptionOrNull() is CancellationException)
        assertThrows(IllegalStateException::class.java) { scope.launch { } }
        assertThrows(IllegalStateException::class.java) { scope.defer { } }
    }

    @Test fun `invalidation is not completed cleanup`() = runBlocking {
        val scope = OwnedResourceScope()
        var cleaned = false
        scope.defer { cleaned = true }
        scope.requestStop()
        assertEquals(ResourceScopeState.Stopping, scope.state)
        assertFalse(cleaned)
        scope.stop()
        assertTrue(cleaned)
    }

    @Test fun `cleanup failure is observable and does not skip other cleanup`() = runBlocking {
        val scope = OwnedResourceScope()
        var cleaned = false
        scope.defer { cleaned = true }
        scope.defer { throw IOException("injected cleanup failure") }
        assertTrue(runCatching { scope.stop() }.exceptionOrNull() is OwnedCleanupException)
        assertTrue(cleaned)
        assertEquals(ResourceScopeState.Failed, scope.state)
        assertEquals(1, scope.pendingCleanupCount)
    }

    @Test fun `cancelled waiter cannot abandon cleanup`() = runBlocking {
        val scope = OwnedResourceScope()
        val entered = CompletableDeferred<Unit>()
        val complete = CompletableDeferred<Unit>()
        scope.launch { entered.complete(Unit); withContext(NonCancellable) { complete.await() } }
        withTimeout(3000) { entered.await() }
        val waiter = launch { scope.stop() }
        while (scope.state == ResourceScopeState.Active) yield()
        waiter.cancelAndJoin()
        assertEquals(ResourceScopeState.Stopping, scope.state)
        complete.complete(Unit)
        scope.stop()
        assertEquals(ResourceScopeState.Stopped, scope.state)
    }

    @Test fun `stuck owner does not block another lifecycle`() = runBlocking {
        val first = OwnedResourceScope()
        val second = OwnedResourceScope()
        val entered = CompletableDeferred<Unit>()
        val complete = CompletableDeferred<Unit>()
        first.launch { entered.complete(Unit); withContext(NonCancellable) { complete.await() } }
        withTimeout(3000) { entered.await() }
        val stop = async { first.stop() }
        try {
            withTimeout(3000) { second.stop() }
            assertFalse(stop.isCompleted)
        } finally {
            complete.complete(Unit)
            stop.await()
        }
    }

    @Test fun `background failure remains observable`() = runBlocking {
        val scope = OwnedResourceScope()
        val work = scope.launch { throw IOException("injected work failure") }
        assertTrue(runCatching { work.awaitCompletion() }.exceptionOrNull() is IOException)
        scope.stop()
        assertEquals(ResourceScopeState.Stopped, scope.state)
        assertEquals(1, scope.workFailures.size)
    }
}
