package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

interface IForbiddenChildScopeBridge { fun borrow(): IChildResourceScope }
class ChildResourceScopeTest {
    @Test fun `child release preserves parent and sibling then parent owns remaining child`() = runBlocking { withTimeout(5000) {
        val parent = OwnedResourceScope(); val sdk: IResourceScope = parent; val a = sdk.createChild(); val b = sdk.createChild(); var stopped = 0
        a.resources.defer { stopped++ }; b.resources.defer { stopped++ }
        assertFalse(a.resources is IChildResourceScope); a.release(); assertEquals(1, stopped); assertEquals(ResourceScopeState.Active, parent.state)
        b.resources.launch { }.awaitCompletion(); assertEquals(1, parent.pendingCleanupCount)
        assertTrue(runCatching { a.resources.defer { } }.isFailure); parent.stop(); assertEquals(2, stopped); assertEquals(0, parent.pendingCleanupCount)
    } }
    @Test fun `repeated session children reclaim parent budget and nesting is bounded`() = runBlocking { withTimeout(5000) {
        val parent = OwnedResourceScope(2)
        repeat(64) { (parent as IResourceScope).createChild().release() }; assertEquals(0, parent.pendingCleanupCount)
        var leaf: IResourceScope = parent; repeat(32) { leaf = leaf.createChild().resources }
        assertTrue(runCatching { leaf.createChild() }.isFailure); parent.stop()
    } }
    @Test fun `cancelled waiter cannot abandon cleanup or pin completed parent slot`() = runBlocking { withTimeout(5000) {
        val parent = OwnedResourceScope(); val child = (parent as IResourceScope).createChild(); val entered = CompletableDeferred<Unit>(); val finish = CompletableDeferred<Unit>()
        child.resources.defer { entered.complete(Unit); finish.await() }
        val waiter = async { child.release() }; entered.await(); waiter.cancel(); waiter.join(); assertEquals(1, parent.pendingCleanupCount)
        finish.complete(Unit); child.release(); assertEquals(0, parent.pendingCleanupCount); parent.stop()
    } }
    @Test fun `failed child cleanup retained and sibling still usable`() = runBlocking { withTimeout(5000) {
        val parent = OwnedResourceScope(); val a = (parent as IResourceScope).createChild(); val b = (parent as IResourceScope).createChild()
        a.resources.defer { throw IOException("Synthetic child cleanup failure") }; assertTrue(runCatching { a.release() }.isFailure)
        b.resources.launch { }.awaitCompletion(); b.release(); assertEquals(1, parent.pendingCleanupCount)
        assertTrue(runCatching { parent.stop() }.isFailure); assertEquals(ResourceScopeState.Failed, parent.state)
        assertTrue(runCatching { (parent as IResourceScope).createChild() }.isFailure)
    } }
    @Test fun `child worker failure is local and does not escalate to parent or sibling work`() = runBlocking { withTimeout(5000) {
        val parent = OwnedResourceScope(); val a = (parent as IResourceScope).createChild(); val b = (parent as IResourceScope).createChild()
        val work = a.resources.launch { throw IOException("Synthetic child worker failure") }
        assertTrue(runCatching { work.awaitCompletion() }.exceptionOrNull() is IOException); b.resources.launch { }.awaitCompletion()
        assertTrue(parent.workFailures.isEmpty()); a.release(); b.release(); parent.stop()
    } }
    @Test fun `ordinary service result cannot leak child resource control`() = runBlocking { withTimeout(5000) {
        val registry = ScopedServiceRegistry(); val owner = OwnedResourceScope(); val cap = CapabilityId.parse("test.child.bridge")
        val manifest = PluginManifest(PluginId.parse("test.child-provider"), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService),
            providedServices = listOf(ProvidedService(cap, "0.1.0")))
        val failure = runCatching { registry.bindPublisher(manifest, PluginInstanceId.new(), owner).publish(cap, IForbiddenChildScopeBridge::class.java) {
            error("Factory must not execute")
        } }.exceptionOrNull()
        assertTrue(failure is ServiceAccessException); assertEquals(PluginFailureCode.Unauthorized, (failure as ServiceAccessException).code); owner.stop()
    } }
}
