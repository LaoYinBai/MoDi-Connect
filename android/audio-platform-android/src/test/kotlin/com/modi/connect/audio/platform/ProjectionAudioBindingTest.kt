package com.modi.connect.audio.platform

import com.modi.connect.core.plugins.*
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.runtime.OwnedResourceScope
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test

class ProjectionAudioBindingTest {
    @Test fun `audio requires exact projection owner and generation`() = runBlocking {
        val scope = OwnedResourceScope(); val request = request(); val handle = Handle()
        val owner = ProjectionOwner.acquireHandle(scope, request.id, request.generation) { handle }
        owner.ensureAudioBinding(request)
        assertNotNull(runCatching { owner.ensureAudioBinding(request.copy(id = BusinessInstanceId.new())) }.exceptionOrNull())
        assertNotNull(runCatching { owner.ensureAudioBinding(request.copy(generation = request.generation.next())) }.exceptionOrNull())
        scope.stop(); assertEquals(1, handle.stops)
    }
    @Test fun `system revocation rejects an otherwise matching audio binding`() = runBlocking {
        val scope = OwnedResourceScope(); val request = request(); val handle = Handle()
        val owner = ProjectionOwner.acquireHandle(scope, request.id, request.generation) { handle }
        handle.revoke(); assertNotNull(runCatching { owner.ensureAudioBinding(request) }.exceptionOrNull())
        scope.stop(); assertEquals(0, handle.stops)
    }
    private fun request() = BusinessInstanceRequest(BusinessInstanceId.new(), BusinessScope.forPeer(PeerId.parse("test-peer")), ExecutionGeneration.from(1))
    private class Handle : IProjectionHandle {
        lateinit var stopped: () -> Unit; var stops = 0
        override fun register(onStopped: () -> Unit) { stopped = onStopped }
        fun revoke() = stopped()
        override fun unregister() { }
        override fun stop() { stops++; stopped() }
    }
}
