package com.modi.connect.pluginhosting

import android.app.Activity
import android.content.Intent
import com.modi.connect.audio.platform.*
import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import com.modi.connect.runtime.OwnedResourceScope

class ProjectionOwnerRuntimeTest {
    @Test fun stopped_scope_rejects_before_acquiring_any_native_handle(): Unit = runBlocking {
        val resources = OwnedResourceScope(); resources.stop(); var created = 0
        assertTrue(runCatching { ProjectionOwner.acquireHandle(resources, BusinessInstanceId.new(), ExecutionGeneration.from(1)) { created++; Handle() } }.isFailure)
        assertEquals(0, created)
    }
    @Test fun close_waits_for_native_ack_and_cancelled_wait_does_not_abandon_cleanup(): Unit = runBlocking {
        val native = Handle(); val resources = OwnedResourceScope()
        val owner = ProjectionOwner.acquireHandle(resources, BusinessInstanceId.new(), ExecutionGeneration.from(1)) { native }
        val waiting = launch { owner.close() }; withTimeout(3000) { native.called.await() }; assertFalse(waiting.isCompleted)
        waiting.cancelAndJoin(); assertEquals(ProjectionState.Closing, owner.state); native.callback!!()
        owner.close(); assertEquals(ProjectionState.Closed, owner.state); assertEquals(1, native.stops); resources.stop()
    }
    @Test fun old_owner_stop_cannot_change_new_generation(): Unit = runBlocking {
        val id = BusinessInstanceId.new(); val oldNative = Handle(); val nextNative = Handle()
        val a = OwnedResourceScope(); val b = OwnedResourceScope()
        val old = ProjectionOwner.acquireHandle(a, id, ExecutionGeneration.from(1)) { oldNative }
        val next = ProjectionOwner.acquireHandle(b, id, ExecutionGeneration.from(2)) { nextNative }
        val late = oldNative.callback!!; late(); assertEquals(ProjectionState.Closed, old.state); assertEquals(ProjectionState.Active, next.state)
        old.close(); late(); assertEquals(ProjectionState.Active, next.state)
        val closing = async { next.close() }; nextNative.called.await(); nextNative.callback!!(); closing.await(); a.stop(); b.stop()
    }
    @Test fun stale_request_and_replayed_result_are_rejected_before_native_acquisition() {
        var valid = true; val request = ProjectionPermissionRequest(BusinessInstanceId.new(), ExecutionGeneration.from(1)) { valid }
        request.accept(Activity.RESULT_OK, Intent()); assertTrue(runCatching { request.accept(Activity.RESULT_OK, Intent()) }.isFailure)
        val stale = ProjectionPermissionRequest(BusinessInstanceId.new(), ExecutionGeneration.from(1)) { valid }; valid = false
        assertTrue(runCatching { stale.accept(Activity.RESULT_OK, Intent()) }.exceptionOrNull() is CancellationException)
    }
    private class Handle : IProjectionHandle {
        var callback: (() -> Unit)? = null; var stops = 0; val called = CompletableDeferred<Unit>()
        override fun register(onStopped: () -> Unit) { callback = onStopped }
        override fun unregister() { callback = null }
        override fun stop() { stops++; called.complete(Unit) }
    }
}
