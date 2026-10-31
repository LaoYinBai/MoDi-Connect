package com.modi.connect.ui.runtime

import com.modi.connect.platform.lifecycle.ApplicationBackendOwner
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test

class ApplicationBackendOwnerTest {
    @Test fun `frontend recreation borrows the same process backend and cannot recreate it after shutdown`() = runBlocking {
        var created = 0; var started = 0; var stopped = 0
        val owner = ApplicationBackendOwner({ created++; Any() }, { started++ }, { stopped++ })
        val firstUi = owner.get(); val secondUi = owner.get()
        assertSame(firstUi, secondUi); assertEquals(1, created); assertEquals(1, started); assertEquals(0, stopped)
        owner.shutdown(); owner.shutdown(); assertEquals(1, stopped)
        assertNotNull(runCatching { owner.get() }.exceptionOrNull())
    }
    @Test fun `start failure retains its instance for cleanup and never silently retries`() = runBlocking {
        var created = 0; var stopped = 0
        val owner = ApplicationBackendOwner({ created++; Any() }, { error("Controlled start failure") }, { stopped++ })
        assertNotNull(runCatching { owner.get() }.exceptionOrNull()); assertNotNull(runCatching { owner.get() }.exceptionOrNull())
        assertEquals(1, created); owner.shutdown(); assertEquals(1, stopped)
    }
    @Test fun `cancelled shutdown waiter does not cancel owned cleanup`() = runBlocking {
        val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        val owner = ApplicationBackendOwner({ Any() }, {}, { entered.complete(Unit); finish.await() }); owner.get()
        val first = launch { owner.shutdown() }; withTimeout(3000) { entered.await() }; first.cancelAndJoin()
        val next = async { owner.shutdown() }; yield(); assertFalse(next.isCompleted)
        finish.complete(Unit); withTimeout(3000) { next.await() }
    }
}
